using static TheOrder.Application.LibraryText;
using System.Globalization;
using System.Text.RegularExpressions;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Legacy;

// One schema for raw display, legacy import and native storage. Validate the source before
// trimming, deduplication or flooring. Recheck constraints affected by canonicalization
// (empty identifiers, escaped URL length, absolute paths) at the field that changes.
internal sealed class LegacyValidation(bool canonical = false, bool preservePathSpelling = false)
{
    private static JsonElement Field(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object) Fail(name);
        if (!parent.TryGetProperty(name, out var value)) Fail(name);
        return value;
    }

    private static string Text(JsonElement e, string name, int max = 1000, bool empty = true, bool canonical = false)
    {
        if (e.ValueKind != JsonValueKind.String) Fail(name);
        return Validate(LegacyJson.String(e), name, max, empty, canonical);
    }

    private string Value(JsonElement e, string name, int max = 1000, bool empty = true) =>
        Text(e, name, max, empty, canonical);

    private string S(JsonElement p, string n, int max = 1000, bool empty = true) => Value(Field(p, n), n, max, empty);

    private string? NullableText(JsonElement p, string n, int max) => Field(p, n).ValueKind == JsonValueKind.Null
        ? null
        : S(p, n, max);

    private static double N(JsonElement p, string n, double max = 1e12)
    {
        var e = Field(p, n);
        if (e.ValueKind != JsonValueKind.Number) Fail(n);
        if (!e.TryGetDouble(out var v) || !double.IsFinite(v) || v < 0 || v > max) Fail(n);
        return v;
    }

    private static double? NullableNumber(JsonElement p, string n, double max = 1e12) =>
        Field(p, n).ValueKind == JsonValueKind.Null ? null : N(p, n, max);

    private static bool Boolean(JsonElement e, string n)
    {
        if (e.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) Fail(n);
        return e.GetBoolean();
    }

    private static JsonElement Array(JsonElement p, string n, int max)
    {
        var e = Field(p, n);
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() > max) Fail(n);
        return e;
    }

    private static ImmutableArray<T> ReadArray<T>(JsonElement p, string n, int max, Func<JsonElement, T> read)
    {
        var array = Array(p, n, max);
        if (array.GetArrayLength() == 0) return [];
        var result = ImmutableArray.CreateBuilder<T>(array.GetArrayLength());
        foreach (var e in array.EnumerateArray()) result.Add(read(e));
        return result.MoveToImmutable();
    }

    private ImmutableArray<string> Strings(JsonElement p, string n, int max = LabelCount)
    {
        var list = ReadArray(p, n, max, e => Value(e, n, LabelLength, false));
        return canonical && list.Length > 1 ? [.. list.Distinct(StringComparer.Ordinal)] : list;
    }

    private string Date(JsonElement p, string n) => Date(p, n, out _);

    private string Date(JsonElement p, string n, out DateTimeOffset d)
    {
        var s = Text(Field(p, n), n, 100, false);
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out d))
            Fail(n);
        return canonical ? d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) : s;
    }

    private string? Url(JsonElement p, string n)
    {
        if (!p.TryGetProperty(n, out var e) || e.ValueKind == JsonValueKind.Null) return null;
        var s = Text(e, n, 8192);
        if (s.Length == 0) return canonical ? null : s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0)
            Fail(n);
        if (!canonical) return s;
        var url = (Trim(s) == s ? uri : new Uri(Trim(s))).AbsoluteUri;
        if (url.Length > 8192) Fail(n);
        return url;
    }

    internal ImmutableArray<LibraryEntry> Read(JsonElement root, CancellationToken cancellation = default,
        bool validateSessionTotals = true)
    {
        if (Text(Field(root, "format"), "format") != "kun-gal-manager") Fail("format");
        if (N(root, "version") != 1) Fail("version");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var normalizedPaths = canonical ? new HashSet<string>(StringComparer.Ordinal) : null;
        return ReadArray(root, "games", 10000, g =>
        {
            cancellation.ThrowIfCancellationRequested();
            var id = S(g, "id", 300, false);
            if (!ids.Add(Trim(id))) Fail("games.id");
            var status = Text(Field(g, "status"), "status");
            if (status is not ("planned" or "playing" or "completed" or "paused" or "dropped"))
                Fail("status");
            var installations = ReadArray(g, "installations", 100, i => Installation(i, paths, normalizedPaths));
            UniqueIds(installations, i => i.Id, "installations.id");
            var preferred = Field(g, "preferredInstallationId").ValueKind == JsonValueKind.Null
                ? null
                : S(g, "preferredInstallationId", 300, false);
            if (preferred is not null && !installations.Any(i => Trim(i.Id) == Trim(preferred)))
                Fail("preferredInstallationId");
            var sessions = ReadArray(g, "sessions", 100000, Session);
            UniqueIds(sessions, s => s.Id, "sessions.id");
            var total = (long)N(g, "totalPlaySeconds");
            if (validateSessionTotals && total < sessions.Sum(s => s.Seconds)) Fail("totalPlaySeconds");

            var metadata = Field(g, "metadata") is { ValueKind: not JsonValueKind.Null } m ? Metadata(m) : null;
            CoverChoice? choice = null;
            if (g.TryGetProperty("coverChoice", out var selected))
            {
                var workId = Text(Field(selected, "workId"), "workId", 20, false);
                if (!Regex.IsMatch(workId, "^[0-9]{1,20}$") || metadata is null || Trim(metadata.Id) != workId)
                    Fail("coverChoice.workId");
                choice = new(workId, Cover(Field(selected, "cover")));
                if (g.TryGetProperty("localCover", out _)) Fail("localCover + coverChoice");
            }
            bool specified = g.TryGetProperty("nonPortraitCoverDisplay", out var mode);
            var display = specified && mode.ValueKind != JsonValueKind.Null
                ? Text(mode, "nonPortraitCoverDisplay")
                : null;
            if (display is not (null or "blur" or "plain" or "crop")) Fail("nonPortraitCoverDisplay");
            return new LibraryEntry(
                Id: id,
                Name: S(g, "name", 2000, false),
                NameIsCustom: g.TryGetProperty("nameIsCustom", out var custom) ? Boolean(custom, "nameIsCustom") : null,
                Metadata: metadata,
                Installations: installations,
                PreferredInstallationId: preferred,
                Status: status,
                PersonalRating: NullableNumber(g, "personalRating", 10),
                Favorite: Boolean(Field(g, "favorite"), "favorite"),
                Categories: Strings(g, "categories"),
                CustomTags: Strings(g, "customTags"),
                Notes: S(g, "notes", 200000),
                TotalPlaySeconds: total,
                PlayCount: (long)N(g, "playCount", 1e8),
                Sessions: sessions,
                AddedAt: Date(g, "addedAt"),
                LastPlayedAt: Field(g, "lastPlayedAt").ValueKind == JsonValueKind.Null ? null : Date(g, "lastPlayedAt"),
                LocalCover: g.TryGetProperty("localCover", out var local) ? ReadLocalCover(local) : null,
                CoverChoice: choice,
                CoverDisplay: new(specified, display));
        });
    }

    private static void UniqueIds<T>(ImmutableArray<T> rows, Func<T, string> id, string field)
    {
        if (rows.Length < 2) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (!seen.Add(Trim(id(row)))) Fail(field);
    }

    private Installation Installation(JsonElement i, HashSet<string> paths, HashSet<string>? normalizedPaths)
    {
        var folder = Text(Field(i, "folderPath"), "folderPath", 32768, false);
        var exe = Field(i, "executablePath").ValueKind == JsonValueKind.Null
            ? null
            : Text(Field(i, "executablePath"), "executablePath", 32768, false);
        var working = i.TryGetProperty("workingDirectory", out var dir) && dir.ValueKind != JsonValueKind.Null
            ? Text(dir, "workingDirectory", 32768, false) : null;
        var workingKey = working is null ? null : LegacyPathIdentity.Create(working);
        var key = Check(folder, exe);
        if (!paths.Add(key)) Fail("installations.folderPath");
        if (normalizedPaths is not null)
        {
            // Normalizing a root or a trailing segment can introduce a collision even
            // when native storage keeps the spelling. Working directory stays literal.
            var normalized = LegacyPathIdentity.Normalize(folder);
            var target = exe is null ? null : LegacyPathIdentity.Normalize(exe);
            if (normalized != folder || target != exe) key = Check(normalized, target);
            if (!normalizedPaths.Add(key)) Fail("installations.folderPath");
            if (!preservePathSpelling) (folder, exe) = (normalized, target);
        }
        return new(S(i, "id", 300, false), folder, exe, ReadArray(i, "arguments", 100, a => Text(a, "arguments", 8192)),
            working);

        string Check(string root, string? program)
        {
            if (root.Length > 32768) Fail("folderPath");
            var folderKey = LegacyPathIdentity.Create(root);
            if (program is not null)
            {
                var exeKey = LegacyPathIdentity.Create(program);
                if (program.Length > 32768 || !LegacyPathIdentity.Contains(folderKey, exeKey) ||
                    !exeKey.EndsWith(".exe", StringComparison.Ordinal))
                    Fail("executablePath");
            }
            if (workingKey is not null && !LegacyPathIdentity.Contains(folderKey, workingKey))
                Fail("workingDirectory");
            return folderKey;
        }
    }

    private PlaySession Session(JsonElement s)
    {
        var started = Date(s, "startedAt", out var start);
        var ended = Date(s, "endedAt", out var end);
        if (end < start) Fail("endedAt");
        return new(S(s, "id", 300, false), started, ended, (long)N(s, "seconds", 366 * 86400));
    }

    internal WorkMetadata Metadata(JsonElement m)
    {
        if (m.ValueKind != JsonValueKind.Object) Fail("id");
        ImmutableArray<WorkCover>? covers = m.TryGetProperty("covers", out _)
            ? ReadArray(m, "covers", 500, Cover)
            : null;
        if (canonical && covers is { Length: > 1 } list)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var urls = new HashSet<string>(StringComparer.Ordinal);
            var distinct = ImmutableArray.CreateBuilder<WorkCover>();
            foreach (var cover in list)
            {
                if (ids.Contains(cover.Id) || urls.Contains(cover.Url)) continue;
                ids.Add(cover.Id);
                urls.Add(cover.Url);
                distinct.Add(cover);
            }
            covers = distinct.ToImmutable();
        }
        return new(S(m, "id", 300, false), S(m, "title", 2000, false), S(m, "originalTitle", 2000),
            Strings(m, "aliases"),
            m.TryGetProperty("titleEvidence", out _) ? ReadArray(m, "titleEvidence", 500, t =>
                new TitleEvidence(S(t, "text", 500, false), S(t, "kind", 100, false),
                    Boolean(Field(t, "isMachine"), "isMachine"), NullableText(t, "language", 100))) : null,
            Url(m, "coverUrl"), covers, Url(m, "bannerUrl"), S(m, "description", 200000),
            NullableText(m, "releaseDate", 100), NullableText(m, "releaseDatePrecision", 100),
            Strings(m, "developers"), Strings(m, "tags", 1000),
            ReadArray(m, "ratings", 30, r => new SourceRating(S(r, "source", 100, false),
                N(r, "score", 100000), N(r, "scale", 100000), NullableNumber(r, "votes"))),
            ReadArray(m, "characters", 500, c => new WorkCharacter(S(c, "id", 300), S(c, "name", 2000),
                S(c, "originalName", 2000), Url(c, "imageUrl"), S(c, "role", 200), Strings(c, "voiceActors"))),
            ReadArray(m, "references", 1000,
                r => new WorkReference(S(r, "source", 100, false), S(r, "id", 300, false), Url(r, "url"))),
            Url(m, "webUrl"), NullableText(m, "contentRating", 200), Date(m, "fetchedAt"));
    }

    private WorkCover Cover(JsonElement c)
    {
        var id = Text(Field(c, "id"), "id", 20, false);
        if (!Regex.IsMatch(id, "^[0-9]{1,20}$")) Fail("covers.id");
        if (!Text(Field(c, "url"), "url", 8192).StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            Fail("covers.url");
        long? Integer(string n)
        {
            var value = NullableNumber(c, n, n == "votes" ? 9007199254740991 : 65535);
            if (!value.HasValue) return null;
            if (value != Math.Floor(value.Value) || n != "votes" && value < 1) Fail(n);
            return (long)value.Value;
        }
        var sexual = Field(c, "sexual") is { ValueKind: not JsonValueKind.Null } e ? Text(e, "sexual") : null;
        if (sexual is not (null or "safe" or "suggestive" or "explicit")) Fail("sexual");
        return new(id, Url(c, "url")!, (int?)Integer("width"), (int?)Integer("height"), Integer("votes"), sexual);
    }

    private static LocalCover ReadLocalCover(JsonElement local)
    {
        const string prefix = "data:image/jpeg;base64,";
        var data = Text(Field(local, "dataUrl"), "dataUrl", prefix.Length + 174764, false);
        if (!data.StartsWith(prefix, StringComparison.Ordinal)) Fail("localCover.dataUrl");
        var encoded = data[prefix.Length..];
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            Fail("localCover.base64");
            throw;
        }
        if (bytes.Length > 128 * 1024 || Convert.ToBase64String(bytes) != encoded || bytes.Length < 4 ||
            bytes[0] != 255 || bytes[1] != 216 || bytes[^2] != 255 || bytes[^1] != 217)
            Fail("localCover.jpeg");
        var width = N(local, "width", 1600);
        var height = N(local, "height", 1600);
        if (width < 1 || height < 1 || width != Math.Floor(width) || height != Math.Floor(height))
            Fail("localCover.dimensions");
        int position = 2, actualWidth = 0, actualHeight = 0;
        bool scan = false;
        while (position + 4 <= bytes.Length)
        {
            if (bytes[position++] != 255) Fail("localCover.jpeg");
            while (position < bytes.Length && bytes[position] == 255) position++;
            if (position + 3 > bytes.Length) Fail("localCover.jpeg");
            var marker = bytes[position++];
            var length = (bytes[position] << 8) | bytes[position + 1];
            if (length < 2 || position + length > bytes.Length || marker == 0 || marker is >= 208 and <= 216)
                Fail("localCover.jpeg");
            if (marker is 192 or 193 or 194)
            {
                if (length < 8) Fail("localCover.jpeg");
                actualHeight = (bytes[position + 3] << 8) | bytes[position + 4];
                actualWidth = (bytes[position + 5] << 8) | bytes[position + 6];
            }
            if (marker == 218)
            {
                scan = true;
                break;
            }
            position += length;
        }
        if (!scan || actualWidth != width || actualHeight != height) Fail("localCover.dimensions");
        return new(data, actualWidth, actualHeight);
    }
}
