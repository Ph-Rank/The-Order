using System.Collections.Immutable;
using System.Text.Json;
using TheOrder.Application;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Legacy;

// Native persistence retains the user's spelling; the Electron oracle codec still models its
// historical path normalization. Both share the same complete schema validation and limits.
public sealed class NativeLibraryCodec : ILibraryCodec
{
    private readonly LegacyLibraryCodec legacy = new();
    private static bool RequiresInterchangeV6(MigrationOrigin origin) => origin.Manager != "potatovn"
        || origin.Review is { HistoryChoice: "add-source-total" } || origin.Review?.AccountedSourceSeconds is not null
        || origin.Fields.Any(f => f?.Target == "history-pending");
    public ImmutableArray<LibraryEntry> Decode(ReadOnlyMemory<byte> document)
    {
        try { return DecodeCore(document); }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or OverflowException or ArgumentException)
        { throw new InvalidDataException("原生 session JSON 无效。", e); }
    }
    private ImmutableArray<LibraryEntry> DecodeCore(ReadOnlyMemory<byte> document, bool readOnly = false)
    {
        JsonDocument input;
        try { input = LegacyLibraryReader.Open(document); }
        catch (JsonException error) { throw new InvalidDataException("旧版书架 JSON 无效。", error); }
        using var json = input;
        ImmutableArray<LibraryEntry> entries;
        // Only validated native checkpoints awaiting the recording minimum may be excluded from the total.
        try { entries = LegacyLibraryCodec.NormalizeDocument(json.RootElement, preservePathSpelling: !readOnly, validateSessionTotals: false); }
        catch (JsonException error) { throw new InvalidDataException("旧版书架 JSON 无效。", error); }
        var games = json.RootElement.GetProperty("games");
        var extras = new List<(int Row, NativeExtras Value)>();
        var row = -1;
        foreach (var game in games.EnumerateArray())
        {
            row++;
            if (!readOnly && game.TryGetProperty("nativeExtras", out var x))
            {
                if (x.ValueKind != JsonValueKind.Object || !x.TryGetProperty("version", out var v) || !v.TryGetInt32(out var version)) throw new InvalidDataException("缺少扩展资料版本。");
                if (version is < 1 or > 9) throw new UnsupportedExtrasSchemaException();
                bool sawRating = false;
                foreach (var property in x.EnumerateObject())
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
                var extra = x.Deserialize<NativeExtras>(NativeSessionCodec.Options) ?? throw new InvalidDataException("空扩展资料。");
                if (extra.ManualPlaytime.IsDefault || extra.Installations.IsDefault || extra.Installations.Any(i => i is null) || extra.Installations.Select(i => i.Id).Distinct().Count() != extra.Installations.Length) throw new InvalidDataException("扩展安装记录无效。");
                if (version < 8 && extra.CollectionBindings is not null || version == 8 && extra.CollectionBindings is null)
                    throw new InvalidDataException("手动同步编号与扩展资料版本不一致。");
                if ((version == 9) != (extra.RatingAspects is not null))
                    throw new InvalidDataException("八维评分与扩展资料版本不一致。");
                if (version == 1 && extra.Installations.Any(i => i.Compatibility?.Auxiliaries is not null)) throw new InvalidDataException("启动覆盖需要扩展资料 v2。");
                if (version < 3 && extra.MigrationOrigins is not null || version == 3 && (extra.MigrationOrigins is null || extra.MigrationOrigins.Value.IsDefaultOrEmpty))
                    throw new InvalidDataException("Migration lineage requires native extras v3.");
                var progressUpdate = extra.MigrationOrigins?.Any(o => o?.ProgressUpdate is not null) == true;
                var reviewed = extra.MigrationOrigins?.Any(o => o?.Review is not null) == true;
                if (version < 7 && extra.MigrationOrigins?.Any(o => o?.HistoryDates is not null) == true)
                    throw new InvalidDataException("导入日期来源记录需要扩展资料 v7。");
                if (version < 6 && extra.MigrationOrigins?.Any(o => o is not null && RequiresInterchangeV6(o)) == true)
                    throw new InvalidDataException("跨管理器或累计相加记录需要扩展资料 v6。");
                if (version < 4 && (extra.ProgressStatus is not null || progressUpdate)
                    || version >= 4 && (extra.ProgressStatus is not (null or "wish") || extra.ProgressStatus == "wish" && LegacyJson.String(game.GetProperty("status")) != "planned")
                    || version == 4 && extra.ProgressStatus is null && !progressUpdate
                    || version < 5 && reviewed || version == 5 && !reviewed)
                    throw new InvalidDataException("进度或人工核验扩展资料与其版本不一致。");
                extras.Add((row, extra));
            }
        }
        // Classify future session schemas before validating cross-record bindings. A future
        // document opens read-only even when an earlier row contains a conflicting invocation.
        row = -1;
        ImmutableArray<LibraryEntry>.Builder? changed = null;
        foreach (var game in games.EnumerateArray())
        {
            var entry = entries[++row];
            if (entry.Sessions.IsEmpty) continue;
            ImmutableArray<PlaySession>.Builder? sessions = null;
            var index = -1;
            long recordedSeconds = 0;
            foreach (var session in game.GetProperty("sessions").EnumerateArray())
            {
                var legacySession = entry.Sessions[++index];
                NativeSession? native = null;
                if (session.TryGetProperty("native", out var marker))
                {
                    try { native = NativeSessionCodec.Read(marker, session.GetProperty("seconds").GetInt64()); }
                    catch (UnsupportedSessionSchemaException) when (readOnly) { }
                }
                if (native?.AwaitingRecordingMinimum != true) recordedSeconds += legacySession.Seconds;
                if (native is null || readOnly && !native.AwaitingRecordingMinimum) continue;
                sessions ??= entry.Sessions.ToBuilder();
                sessions[index] = legacySession with { Native = native };
            }
            if (recordedSeconds > entry.TotalPlaySeconds)
                throw new InvalidDataException("已记录的会话时长超过书架累计游玩时长。原文件未修改。");
            if (sessions is null) continue;
            changed ??= entries.ToBuilder();
            changed[row] = entry with { Sessions = sessions.MoveToImmutable() };
        }
        if (changed is not null && !readOnly) ValidateSessionBindings(changed);
        // Ordinary rows already passed structural and recorded-playtime validation.
        // Only augmented rows have additional domain fields that require validation.
        foreach (var (position, x) in extras)
        {
            changed ??= entries.ToBuilder();
            var entry = changed[position];
            if (x.Installations.Any(i => !entry.Installations.Any(existing => existing.Id == i.Id))) throw new InvalidDataException("扩展安装不存在。");
            entry = entry with { Status = x.ProgressStatus ?? entry.Status, ManualPlaytime = x.ManualPlaytime, GuidePaths = x.GuidePaths, MetadataMix = NormalizeMix(x.MetadataMix), MigrationOrigins = x.MigrationOrigins ?? [], CollectionBindings = x.CollectionBindings, RatingAspects = x.RatingAspects,
                Installations = x.Installations.IsEmpty ? entry.Installations : [.. entry.Installations.Select(i => x.Installations.FirstOrDefault(a => a.Id == i.Id) is { } a ? i with { SaveFolder = a.SaveFolder, SteamAppId = a.SteamAppId, Compatibility = a.Compatibility } : i)] };
            LibraryExtras.Validate(entry);
            changed[position] = entry;
        }
        return changed?.MoveToImmutable() ?? entries;
    }
    private static void ValidateRatingShape(JsonElement scores)
    {
        foreach (var field in scores.EnumerateObject())
            if (field.Name is not ("art" or "story" or "music" or "character" or "route" or "system" or "voice" or "replayValue"))
                throw new UnsupportedExtrasSchemaException();
        // Deserialization requires all eight constructor arguments. An extra occurrence
        // must also fail instead of replacing the first value on the next save.
        if (scores.GetPropertyCount() != RatingAspects.Count) throw new InvalidDataException("八维评分字段重复或不完整。");
    }
    private static void ValidateSessionBindings(ImmutableArray<LibraryEntry>.Builder entries)
    {
        var nativeIds = new Dictionary<string, NativeSession>(StringComparer.Ordinal);
        foreach (var entry in entries)
        foreach (var session in entry.Sessions)
        {
            if (session.Native is not { } value) continue;
            if (!Guid.TryParseExact(session.Id, "D", out _) || !value.IsTerminal && value.GameId != entry.Id)
                throw new InvalidDataException("原生 session binding 无效。");
            // Historical aliases can contain the same terminal invocation before an explicit merge.
            if (nativeIds.TryGetValue(session.Id, out var previous) && (!value.IsTerminal || previous != value))
                throw new InvalidDataException("冲突的 native SessionId。");
            nativeIds[session.Id] = value;
        }
    }
    public LibraryDocument Inspect(ReadOnlyMemory<byte> document, string exportedAt)
    {
        ImmutableArray<LibraryEntry> entries;
        try { entries = Decode(document); }
        catch (UnsupportedExtrasSchemaException) { return new(LibraryAccess.ValidReadOnly, DecodeCore(document, readOnly: true), null, "当前版本只能读取，不能覆盖未来扩展字段。"); }
        catch (UnsupportedSessionSchemaException) { return new(LibraryAccess.ValidReadOnly, DecodeCore(document, readOnly: true), null, "UnsupportedSessionSchema：当前版本只能读取，不能覆盖未来 Session 字段。"); }
        catch (InvalidDataException e) { return new(LibraryAccess.InvalidInput, [], null, e.Message); }
        try { return new(LibraryAccess.ValidWritable, entries, Encode(entries, exportedAt)); }
        catch (LibraryWriteLimitException e) { return new(LibraryAccess.ValidReadOnly, entries, null, e.Message); }
    }
    public byte[] Encode(ImmutableArray<LibraryEntry> entries, string exportedAt)
    {
        if (entries.Any(e => !GameProgress.Valid(e.Status))) throw new InvalidDataException("游玩状态无效。");
        // Old clients recognize the legacy fallback but stop at unknown extras in read-only mode.
        // Do not place an unknown enum into the legacy JSON and risk treating the library as corrupt.
        if (!entries.Any(e => HasExtras(e) || e.Sessions.Any(s => s.Native is not null)))
            return legacy.Encode(entries, exportedAt);
        // Both the indented legacy projection and the extended document must fit the write limit.
        _ = legacy.Encode([.. entries.Select(LegacyProgress)], exportedAt);
        var games = entries.Select(e =>
        {
            var projected = LegacyLibraryCodec.Project(LegacyProgress(e));
            LibraryExtras.Validate(e);
            if (HasExtras(e)) projected["nativeExtras"] = new NativeExtras(e.RatingAspects is not null ? 9 : e.CollectionBindings is not null ? 8 : e.MigrationOrigins.Any(o => o.HistoryDates is not null) ? 7 : e.MigrationOrigins.Any(RequiresInterchangeV6) ? 6 : e.MigrationOrigins.Any(o => o.Review is not null) ? 5 : e.Status == "wish" || e.MigrationOrigins.Any(o => o.ProgressUpdate is not null) ? 4 : !e.MigrationOrigins.IsEmpty ? 3 : e.Installations.Any(i => i.Compatibility?.Auxiliaries is not null) ? 2 : 1, e.ManualPlaytime, e.GuidePaths, NormalizeMix(e.MetadataMix),
                [.. e.Installations.Where(i => i.SaveFolder is not null || i.SteamAppId is not null || i.Compatibility is not null).Select(i => new InstallationExtras(i.Id, i.SaveFolder, i.SteamAppId, i.Compatibility))], e.MigrationOrigins.IsEmpty ? null : e.MigrationOrigins, e.Status == "wish" ? "wish" : null, e.CollectionBindings, e.RatingAspects);
            projected["sessions"] = e.Sessions.Select(s =>
            {
                var record = new Dictionary<string, object?> { ["id"] = s.Id, ["startedAt"] = s.StartedAt, ["endedAt"] = s.EndedAt, ["seconds"] = s.Seconds };
                if (s.Native is { } n)
                {
                    n.Validate();
                    if (n.Accumulated100ns / NativeSession.TicksPerSecond != s.Seconds) throw new InvalidDataException("Session marker 不一致。");
                    record["native"] = n;
                }
                return record;
            });
            return projected;
        });
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { format = "kun-gal-manager", version = 1, exportedAt, games }, NativeSessionCodec.Options);
        if (bytes.Length > LegacyLibraryReader.MaximumBytes) throw new LibraryWriteLimitException();
        return bytes;
    }
    public string InstallationKey(string path) => legacy.InstallationKey(path);
    public string EvidenceIdentity(LibraryEntry entry) => legacy.EvidenceIdentity(entry);
    public bool ProtectsName(LibraryEntry entry) => legacy.ProtectsName(entry);
    public WorkMetadata NormalizeWork(WorkMetadata work) => legacy.NormalizeWork(work);
    private MetadataMix? NormalizeMix(MetadataMix? mix)
    {
        if (mix is null) return null;
        if (mix.Layers.IsDefault || mix.Layers.Any(x => x is null || x.Work is null)) throw new InvalidDataException("资料源配置无效。");
        return mix with { Base = mix.Base is null ? null : legacy.NormalizeWork(mix.Base), Layers = [.. mix.Layers.Select(x => x with { Work = legacy.NormalizeWork(x.Work) })] };
    }
    private static LibraryEntry LegacyProgress(LibraryEntry e) => e.Status == "wish" ? e with { Status = "planned" } : e;
    private static bool HasExtras(LibraryEntry e) => e.Status == "wish" || !e.MigrationOrigins.IsEmpty || !e.ManualPlaytime.IsEmpty || !e.GuidePaths.IsEmpty || e.MetadataMix is not null || e.CollectionBindings is not null || e.RatingAspects is not null || e.Installations.Any(i => i.SaveFolder is not null || i.SteamAppId is not null || i.Compatibility is not null);
    private sealed record InstallationExtras(string Id, string? SaveFolder, string? SteamAppId, LaunchCompatibility? Compatibility);
    private sealed record NativeExtras(int Version, ImmutableArray<ManualPlaytime> ManualPlaytime, ImmutableArray<string> GuidePaths, MetadataMix? MetadataMix, ImmutableArray<InstallationExtras> Installations,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ImmutableArray<MigrationOrigin>? MigrationOrigins = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ProgressStatus = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] CollectionBindings? CollectionBindings = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] RatingAspects? RatingAspects = null);
}
internal sealed class UnsupportedExtrasSchemaException : Exception;
