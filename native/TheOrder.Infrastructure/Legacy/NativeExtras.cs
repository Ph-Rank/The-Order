using System.Text.Json.Serialization;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Legacy;

internal sealed class UnsupportedExtrasSchemaException : Exception;

internal sealed record InstallationExtras(string Id, string? SaveFolder, string? SteamAppId,
    LaunchCompatibility? Compatibility);

// This shape is persisted. Keep field order and the distinction between absent
// and null values. An unknown field means a future writer owns the document.
internal sealed record NativeExtras(int Version, ImmutableArray<ManualPlaytime> ManualPlaytime,
    ImmutableArray<string> GuidePaths, MetadataMix? MetadataMix, ImmutableArray<InstallationExtras> Installations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ImmutableArray<MigrationOrigin>? MigrationOrigins = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ProgressStatus = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    CollectionBindings? CollectionBindings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RatingAspects? RatingAspects = null)
{
    internal static bool NeededFor(LibraryEntry e) => e.Status == "wish" || !e.MigrationOrigins.IsEmpty ||
        !e.ManualPlaytime.IsEmpty || !e.GuidePaths.IsEmpty || e.MetadataMix is not null ||
        e.CollectionBindings is not null || e.RatingAspects is not null ||
        e.Installations.Any(HasOverrides);

    private static bool HasOverrides(Installation i) =>
        i.SaveFolder is not null || i.SteamAppId is not null || i.Compatibility is not null;

    internal static NativeExtras From(LibraryEntry e, MetadataMix? mix)
    {
        var installs = e.Installations.Where(HasOverrides)
            .Select(i => new InstallationExtras(i.Id, i.SaveFolder, i.SteamAppId, i.Compatibility))
            .ToImmutableArray();
        var extras = new NativeExtras(0, e.ManualPlaytime, e.GuidePaths, mix, installs,
            e.MigrationOrigins.IsEmpty ? null : e.MigrationOrigins, e.Status == "wish" ? "wish" : null,
            e.CollectionBindings, e.RatingAspects);
        return extras with { Version = extras.RequiredVersion() };
    }

    internal static NativeExtras Read(JsonElement game, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("version", out var v) ||
            !v.TryGetInt32(out var version))
            throw new InvalidDataException("缺少扩展资料版本。");
        if (version is < 1 or > 9) throw new UnsupportedExtrasSchemaException();
        bool sawRating = false;
        foreach (var property in value.EnumerateObject())
        {
            if (property.NameEquals("ratingAspects"))
            {
                if (sawRating) throw new InvalidDataException("八维评分字段重复。");
                sawRating = true;
                if (property.Value.ValueKind == JsonValueKind.Object) ValidateRatingShape(property.Value);
            }
            else if (property.Name is not ("version" or "manualPlaytime" or "guidePaths" or "metadataMix"
                or "installations" or "migrationOrigins" or "progressStatus" or "collectionBindings"))
                throw new UnsupportedExtrasSchemaException();
        }
        var extra = value.Deserialize<NativeExtras>(NativeSessionCodec.Options) ??
            throw new InvalidDataException("空扩展资料。");
        if (extra.ManualPlaytime.IsDefault || extra.Installations.IsDefault ||
            extra.Installations.Any(i => i is null) ||
            extra.Installations.Select(i => i.Id).Distinct().Count() != extra.Installations.Length)
            throw new InvalidDataException("扩展安装记录无效。");
        extra.ValidateVersion(game);
        return extra;
    }

    private static void ValidateRatingShape(JsonElement scores)
    {
        foreach (var field in scores.EnumerateObject())
            if (field.Name is not ("art" or "story" or "music" or "character" or "route" or "system" or
                "voice" or "replayValue"))
                throw new UnsupportedExtrasSchemaException();
        // Deserialization requires all eight constructor arguments. An extra occurrence
        // must also fail instead of replacing the first value on the next save.
        if (scores.GetPropertyCount() != RatingAspects.Count)
            throw new InvalidDataException("八维评分字段重复或不完整。");
    }

    internal ImmutableArray<Installation> RestoreInstallations(ImmutableArray<Installation> originals)
    {
        if (Installations.IsEmpty) return originals;

        // Legacy validation guarantees unique ids. Preserve the original order.
        var positions = new Dictionary<string, int>(originals.Length, StringComparer.Ordinal);
        for (var i = 0; i < originals.Length; i++) positions.Add(originals[i].Id, i);
        var result = originals.ToBuilder();
        foreach (var extra in Installations)
        {
            if (extra.Id is null || !positions.TryGetValue(extra.Id, out var index))
                throw new InvalidDataException("扩展安装不存在。");
            result[index] = originals[index] with
            {
                SaveFolder = extra.SaveFolder,
                SteamAppId = extra.SteamAppId,
                Compatibility = extra.Compatibility
            };
        }
        return result.MoveToImmutable();
    }

    private static bool RequiresInterchangeV6(MigrationOrigin origin) => origin.Manager != "potatovn"
        || origin.Review is { HistoryChoice: "add-source-total" } || origin.Review?.AccountedSourceSeconds is not null
        || origin.Fields.Any(f => f?.Target == "history-pending");

    // New writes use the smallest viable version. Historic v2, v6 and v7 writers
    // could leave their version in place after the field was removed.
    private int RequiredVersion()
    {
        if (RatingAspects is not null) return 9;
        if (CollectionBindings is not null) return 8;
        if (MigrationOrigins?.Any(o => o?.HistoryDates is not null) == true) return 7;
        if (MigrationOrigins?.Any(o => o is not null && RequiresInterchangeV6(o)) == true) return 6;
        if (MigrationOrigins?.Any(o => o?.Review is not null) == true) return 5;
        if (ProgressStatus is not null || MigrationOrigins?.Any(o => o?.ProgressUpdate is not null) == true)
            return 4;
        if (MigrationOrigins is not null) return 3;
        return Installations.Any(i => i.Compatibility?.Auxiliaries is not null) ? 2 : 1;
    }

    private void ValidateVersion(JsonElement game)
    {
        if (ProgressStatus is not (null or "wish") || ProgressStatus == "wish" &&
            LegacyJson.String(game.GetProperty("status")) != "planned")
            throw new InvalidDataException("进度或人工核验扩展资料与其版本不一致。");
        int required = RequiredVersion();
        if (Version == 3 && MigrationOrigins is not { IsDefaultOrEmpty: false })
            throw new InvalidDataException("Migration lineage requires native extras v3.");
        if (Version == required || Version > required && Version is 2 or 6 or 7) return;
        throw new InvalidDataException(Math.Max(Version, required) switch
        {
            9 => "八维评分与扩展资料版本不一致。",
            8 => "手动同步编号与扩展资料版本不一致。",
            7 => "导入日期来源记录需要扩展资料 v7。",
            6 => "跨管理器或累计相加记录需要扩展资料 v6。",
            3 => "Migration lineage requires native extras v3.",
            2 => "启动覆盖需要扩展资料 v2。",
            _ => "进度或人工核验扩展资料与其版本不一致。"
        });
    }
}
