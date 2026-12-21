using System.Globalization;
using TheOrder.Application.Migrations;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Migration;

// Reads the JSON produced by PotatoVN's ExportTask, not its live LiteDB database.
// The pinned upstream writer/model/converters and supported layouts are recorded in docs/migration-v1.md.
public sealed partial class PotatoVnImportAdapter(TimeZoneInfo? sourceTimeZone = null) : ILibraryMigrationAdapter
{
    private const string Manager = "potatovn";

    public async Task<ImportDataset> ReadAsync(Stream source, string documentDigest,
        CancellationToken cancellation = default)
    {
        if (!source.CanSeek || source.Length > ImportValidation.MaximumArchiveBytes ||
            !MigrationLineage.Digest(documentDigest))
            throw new InvalidDataException("SOURCE_SIZE_OR_STREAM_UNSUPPORTED");
        var signature = new byte[4];
        int length = await source.ReadAtLeastAsync(signature, 4, false, cancellation);
        source.Position = 0;
        if (length == 4 && signature[0] == 'P' && signature[1] == 'K')
        {
            using var archive = new InterchangeArchive(source, cancellation, portableNames: false);
            return ReadArchive(archive, documentDigest, cancellation);
        }
        var size = source.Length;
        if (size > InterchangeArchive.MaximumJsonBytes)
            throw new InvalidDataException("SOURCE_METADATA_TOO_LARGE");
        var bytes = new byte[size];
        if (await source.ReadAtLeastAsync(bytes, bytes.Length, false, cancellation) != size || source.ReadByte() != -1)
            throw new InvalidDataException("SOURCE_CHANGED_DURING_PREVIEW");
        return Parse(new() { ["data.galgames.json"] = Json(bytes, cancellation) }, true, documentDigest, cancellation);
    }

    internal ImportDataset ReadArchive(InterchangeArchive archive, string documentDigest,
        CancellationToken cancellation)
    {
        var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var name in archive.Entries.Keys)
            if (name is "data.galgames.json" or "data.categoryGroups.json" or "data.galgameSources.json" or
                "data.dataStatus.json")
                data.Add(name, Json(archive.Read(name, cancellation), cancellation));
        return Parse(data, false, documentDigest, cancellation);
    }

    private static JsonElement Json(ReadOnlyMemory<byte> bytes, CancellationToken cancellation)
    {
        if (bytes.Span.StartsWith(System.Text.Encoding.UTF8.Preamble)) bytes = bytes[3..];
        try
        {
            return ImportJson.Parse(bytes, cancellation, allowUnderscoreType: true);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("SOURCE_JSON_INVALID", ex);
        }
    }

    private ImportDataset Parse(Dictionary<string, JsonElement> data, bool single, string documentDigest,
        CancellationToken cancellation)
    {
        if (!data.TryGetValue("data.galgames.json", out var games) || games.ValueKind != JsonValueKind.Array
            || games.GetArrayLength() > ImportValidation.MaximumGames)
            throw new InvalidDataException("POTATOVN_EXPORT_LAYOUT_UNSUPPORTED");
        if (single && games.GetArrayLength() == 0)
            throw new InvalidDataException("EMPTY_JSON_REQUIRES_EXPORT_CONTAINER");
        if (games.GetArrayLength() > 0 && !games.EnumerateArray()
            .Any(g => g.ValueKind == JsonValueKind.Object && g.TryGetProperty("Name", out _) &&
                g.TryGetProperty("Ids", out _) && g.TryGetProperty("TotalPlayTime", out _)))
            throw new InvalidDataException("POTATOVN_EXPORT_LAYOUT_UNSUPPORTED");
        if (data.TryGetValue("data.dataStatus.json", out var status))
        {
            if (status.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("POTATOVN_STATUS_INVALID");
            if (status.TryGetProperty("FormatVersion", out _) || status.TryGetProperty("Version", out _))
                throw new InvalidDataException("POTATOVN_EXPLICIT_VERSION_UNSUPPORTED");
            foreach (var field in status.EnumerateObject())
                if (field.Name.Contains("LiteDb", StringComparison.OrdinalIgnoreCase) &&
                    field.Value.ValueKind != JsonValueKind.False)
                    throw new InvalidDataException("LIVE_DATABASE_IS_NOT_AN_EXPORT");
        }
        var result = ImportRecord.Dataset(Manager, documentDigest, games.EnumerateArray(), ParseGame,
            cancellation, firstRowNumber: 0) with { SourceTimeZone = sourceTimeZone?.Id };
        if (data.ContainsKey("data.galgameSources.json") || data.ContainsKey("data.categoryGroups.json"))
            result = new ExportLinks(result).Join(data, cancellation);
        ImportValidation.Validate(result);
        return result;
    }

    // The array positions are part of PotatoVN's export format. The writer uses the same table.
    internal static readonly ImmutableArray<string> PlayTypes =
        [GameProgress.Default, "playing", "completed", "paused", "dropped", "wish"];
    internal static readonly ImmutableArray<(string Provider, int Position)> IdentitySlots =
        [("vndb", 0), ("bangumi", 1), ("steam", 7)];

    private ImportGame ParseGame(JsonElement row)
    {
        var path = Text(row.At("Path"), 2048);
        var game = ReadIdentity(row, path);
        ReadPlaytime(row, game);
        ReadProgress(row, game);
        ReadDates(row, game);
        ReadLegacyInstallation(row, path, game);
        ReportUnsupportedFields(row, game);
        return game.Snapshot();
    }

    private static ImportRecord ReadIdentity(JsonElement row, string path)
    {
        var exported = row.At("Ids");
        if (exported.ValueKind != JsonValueKind.Array || exported.GetArrayLength() is < 2 or > 32 ||
            !row.TryGetProperty("TotalPlayTime", out _))
            throw new InvalidDataException("Unknown game layout.");
        var name = Text(row.At("Name").At("Value"), 2000);
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException();
        var original = Text(row.At("OriginalName").At("Value"), 2000);
        var ids = new List<ImportedIdentity>();
        var invalidIds = 0;
        foreach (var (provider, position) in IdentitySlots)
        {
            if (position >= exported.GetArrayLength()) continue;
            var value = Text(exported[position], 200);
            if (value.Length == 0) continue;
            if (NormalizeId(provider, value) is { } clean)
                ids.Add(new(provider, clean));
            else
                invalidIds++;
        }
        var uuid = Text(row.At("Uuid"), 200);
        if (uuid.Length > 0 && !Guid.TryParseExact(uuid, "D", out _))
            throw new InvalidDataException("Invalid source UUID.");
        var sourceId = uuid.Length > 0 ? uuid.ToLowerInvariant() : "legacy-" + ImportHash.Of(new { name, ids, path });
        var game = new ImportRecord(Manager, sourceId, name)
        {
            Original = original,
            Aliases = [Text(row.At("CnName"), 2000), Text(row.At("ChineseName").At("Value"), 2000), original],
            Ids = ids
        };
        for (var i = 0; i < invalidIds; i++) game.Issue("Ids", "INVALID_EXTERNAL_ID_IGNORED");
        return game;
    }

    private static void ReadPlaytime(JsonElement row, ImportRecord game)
    {
        game.Total = checked(row.At("TotalPlayTime").Int(1_000_000_000) * 60);
        if (row.TryGetProperty("PlayCount", out var count)) game.Count = count.Int(1_000_000_000);
        if (row.At("PlayedTime") is not { ValueKind: JsonValueKind.Object } played) return;
        foreach (var day in played.EnumerateObject())
        {
            var minutes = day.Value.Int(1440);
            if (!DateOnly.TryParseExact(day.Name, ["yyyy/M/d", "yyyy-MM-dd"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) || date.Year is < 2 or > 9998)
            {
                game.Issue("PlayedTime", "AMBIGUOUS_DATE_KEPT_UNDATED");
                continue;
            }
            if (minutes > 0) game.Days.Add(new(date, checked(minutes * 60)));
        }
        game.Days.Sort((a, b) => a.Date.CompareTo(b.Date));
        if (game.Days.Select(d => d.Date).Distinct().Count() != game.Days.Count ||
            game.Days.Sum(d => d.Seconds) > game.Total)
        {
            game.Review = true;
            game.Days.Clear();
            game.Issue("PlayedTime", "SOURCE_TOTAL_DAILY_CONFLICT");
        }
    }

    private static void ReadProgress(JsonElement row, ImportRecord game)
    {
        var code = (int)row.At("PlayType").Int(100);
        if (code < PlayTypes.Length) game.Status = PlayTypes[code];
        else
        {
            game.Review = true;
            game.Issue("PlayType", "UNKNOWN_STATE_REQUIRES_REVIEW");
        }
        var rate = row.At("MyRate").Int(10);
        game.Rating = rate == 0 ? null : rate;
        game.Notes = Text(row.At("Comment"), 20000);
        game.Tags = row.At("Tags").At("Value").Items().Select(tag => Text(tag, 200))
            .Where(tag => tag.Length > 0).Distinct(StringComparer.Ordinal).Take(ImportValidation.MaximumLabels + 1).ToList();
        if (game.Tags.Count > ImportValidation.MaximumLabels) throw new InvalidDataException("Too many tags.");
    }

    private void ReadDates(JsonElement row, ImportRecord game)
    {
        var last = LocalDateText(row.At("LastPlayTime")) ?? LocalDateText(row.At("LastPlay").At("Value"));
        (game.Last, game.LastLocal) = Resolve(last, "LastPlayTime");
        (game.Added, game.AddedLocal) = Resolve(LocalDateText(row.At("AddTime")), "AddTime");

        (DateTimeOffset?, string?) Resolve(string? text, string field)
        {
            if (text is null) return default;
            if (Instant(text) is { } instant) return (instant, null);
            game.Issue(field, "LOCAL_TIME_NOT_CONVERTED_PRESERVED_IN_LINEAGE");
            return (null, text);
        }
    }

    private static void ReadLegacyInstallation(JsonElement row, string path, ImportRecord game)
    {
        if (path.Length == 0) return;
        if (ImportPaths.Folder(path) is not { } folder)
        {
            game.Review = true;
            game.Issue("Path", "INVALID_OR_UNRESOLVED_INSTALLATION_PATH");
            return;
        }
        var raw = Text(row.At("ExePath"), 2048);
        var exe = ImportPaths.Executable(folder, raw);
        if (raw.Length > 0 && exe is null)
            game.Issue("ExePath", "UNSAFE_EXECUTABLE_NOT_IMPORTED");
        game.Installations.Add(new("legacy", folder, exe));
        game.Issue("Path", "PATH_EXISTENCE_NOT_PROBED");
    }

    private static void ReportUnsupportedFields(JsonElement row, ImportRecord game)
    {
        foreach (var field in new[]
        {
            "ExeArguments", "RunAsAdmin", "RunInLocaleEmulator", "EnableMagpie", "MuteInBackground",
            "SavePath", "ImagePath", "HeaderImagePath", "KeyMappings", "IdForPlugins"
        })
        {
            if (row.TryGetProperty(field, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.False)
                && value.ToString() is not ("" or "[]" or "{}"))
                game.Issue(field, "UNSUPPORTED_OR_AUXILIARY_FIELD_NOT_IMPORTED");
        }
    }

    private static string? NormalizeId(string provider, string value)
    {
        if (provider == "vndb" && value.StartsWith('v')) value = value[1..];
        var id = provider == "vndb" ? "v" + value : value;
        return MigrationLineage.Identity(new(provider, id)) ? id : null;
    }

    private static string Text(JsonElement element, int max)
    {
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
        if (element.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Expected text.");
        var s = element.GetString()!;
        if (s.Length > max || s.Contains('\0'))
            throw new InvalidDataException("Text outside supported range.");
        return s;
    }

    private static string? LocalDateText(JsonElement element)
    {
        var s = Text(element, 100);
        return s.Length == 0 || s.StartsWith("0001-01-01", StringComparison.Ordinal) ? null : s;
    }

    private DateTimeOffset? Instant(string? text)
    {
        if (text is null) return null;
        if (System.Text.RegularExpressions.Regex.IsMatch(text, "(Z|[+-][0-9]{2}:[0-9]{2})$")
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time))
            return time;
        if (sourceTimeZone is null || !DateTime.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
            "yyyy-MM-dd'T'HH:mm:ss"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return null;
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (sourceTimeZone.IsAmbiguousTime(local) || sourceTimeZone.IsInvalidTime(local))
            return null;
        return new DateTimeOffset(local, sourceTimeZone.GetUtcOffset(local));
    }
}
