using System.Runtime.CompilerServices;

namespace TheOrder.Platform.Windows;

// A Native Profile user-data component. It shares the existing profile pins,
// writer ownership and atomic file primitive, and has no remote-cache eviction.
public sealed partial class IsolatedMediaIdentityDecisions(NativeConfiguration configuration,
    Func<PersistenceStage, Task>? persistenceProbe = null) : IMediaIdentityDecisions
{
    public const string DirectoryName = "native-media-identities-v1";
    public const string LegacyArchiveName = "legacy-confirmations.json";
    private const int MaximumBytes = 8 * 1024 * 1024;
    private static readonly ConditionalWeakTable<NativeProfileStore, SemaphoreSlim> Gates = new();
    private readonly SemaphoreSlim serial = configuration.Profile is { } owner
        ? Gates.GetValue(owner, _ => new(1, 1))
        : new(1, 1);
    private readonly HashSet<MediaIdentityPurpose> initialized = [];
    private const int FileLimit = 128;

    internal ProfileMetadataCache MetadataCache(string directory) =>
        new(configuration, directory, FileLimit, 64L * 1024 * 1024, persistenceProbe);

    public Task InitializeAsync(CancellationToken cancellation = default) => Run(async (root, profile) =>
    {
        foreach (var purpose in Enum.GetValues<MediaIdentityPurpose>())
            await Initialize(root, profile, purpose, cancellation).ConfigureAwait(false);
        return true;
    }, cancellation);

    public Task ArchiveLegacyAsync(MediaIdentityPurpose purpose, CancellationToken cancellation) =>
        Run(async (root, profile) =>
        {
            await Initialize(root, profile, purpose, cancellation).ConfigureAwait(false);
            return true;
        }, cancellation);

    public Task<MediaIdentityDecisionDocument> ReadAsync(MediaIdentityContext source, CancellationToken cancellation)
    {
        if (!source.IsValid) throw new InvalidDataException("跨站关联来源身份无效。");
        return Run(async (root, profile) =>
        {
            var current = ReadDocument(root, profile, source.Anchor, out var file);
            if (current is not null)
            {
                // Repair a secondary migration receipt after a successful
                // primary commit. Failure here cannot hide a valid user choice.
                foreach (var row in current.Decisions
                    .Where(d => d.Origin == MediaIdentityDecisionOrigin.LegacyConfirmation))
                    try
                    {
                        await AssignLegacySource(root, profile, row.Context, cancellation).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return current;
            }
            var legacy = await Initialize(root, profile, source.Anchor.Purpose, cancellation).ConfigureAwait(false);
            var choices = legacy.Where(x => !x.Automatic && x.Purpose == source.Anchor.Purpose &&
                x.Fingerprint == source.Fingerprint).ToArray();
            if (choices.Length == 0)
                // A legacy fingerprint cannot reveal its source ID. If facts
                // changed before the first upgrade, abstain rather than silently
                // replacing an unassigned historical choice by an automatic one.
                return MediaIdentityDecisionDocument.Empty(source.Anchor) with
                {
                    HasLegacyConflict = legacy.Any(x => !x.Automatic && x.Purpose == source.Anchor.Purpose &&
                        x.SourceAnchor is null)
                };
            var target = choices[0].Target;
            MediaIdentityDecisionDocument imported;
            if (!MediaIdentityDecisionRules.Compatible(source.Anchor, target) || choices.Any(x =>
                x.Target != target || x.NeedsReview || x.SourceAnchor is { } assigned && assigned != source.Anchor))
                imported = new(source.Anchor, 1, []) { HasLegacyConflict = true };
            else
            {
                var choice = choices.OrderByDescending(x => x.ConfirmedAtUtc).First();
                imported = new(source.Anchor, 1,
                    [new(choice.Target, MediaIdentityDecisionKind.Confirmed, source, "", null,
                    choice.ConfirmedAtUtc, MediaIdentityDecisionOrigin.LegacyConfirmation, choice.Evidence)]);
            }
            await file.ReplaceAsync(imported, cancellation).ConfigureAwait(false);
            try
            {
                await AssignLegacySource(root, profile, source, cancellation).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return imported;
        }, cancellation);
    }

    public Task<MediaIdentityDecisionDocument> ApplyAsync(MediaIdentityDecision decision,
        long expectedRevision, CancellationToken cancellation)
    {
        if (!MediaIdentityDecisionRules.Valid(decision))
            throw new InvalidDataException("跨站关联决定无效。");
        // Snapshot before yielding; neither UI arrays nor cache state authorize a write.
        return Run(async (root, profile) =>
        {
            var anchor = decision.Context.Anchor;
            var current = ReadDocument(root, profile, anchor, out var file);
            if (current is null)
                await Initialize(root, profile, anchor.Purpose, cancellation).ConfigureAwait(false);
            current ??= MediaIdentityDecisionDocument.Empty(anchor);
            var next = MediaIdentityDecisionRules.Apply(current, decision, expectedRevision);
            await file.ReplaceAsync(next, cancellation).ConfigureAwait(false);
            return next;
        }, cancellation);
    }

    private async Task<LegacyMediaIdentityChoice[]> Initialize(string root, NativeProfileStore profile,
        MediaIdentityPurpose purpose, CancellationToken cancellation)
    {
        var file = LegacyFile(root, profile);
        var archived = file.Value;
        var existing = archived ?? [];
        if (existing.Length > 16384 || existing.Any(x => !LegacyValid(x)))
            throw new IOException("历史关联备份内容无效，原文件保留。");
        if (archived is not null && initialized.Contains(purpose)) return existing;
        var collected = new List<LegacyMediaIdentityChoice>(existing);
        var directory = purpose switch
        {
            MediaIdentityPurpose.AniListMedia => IsolatedAniListCache.DirectoryName,
            MediaIdentityPurpose.MusicRelease => IsolatedMusicBrainzCache.DirectoryName,
            _ => null
        };
        if (directory is not null)
        {
            var source = Path.Combine(Path.GetDirectoryName(root)!, directory);
            using var pins = WindowsPathPins.ProfileChild(source, create: false);
            var files = pins is null ? [] : Directory.EnumerateFiles(source, "*.json").Take(FileLimit + 1).ToArray();
            if (files.Length > FileLimit) throw new IOException("旧关联缓存超出既有边界，未猜测或删除历史记录。");
            foreach (var path in files)
            {
                cancellation.ThrowIfCancellationRequested();
                if (purpose == MediaIdentityPurpose.AniListMedia)
                {
                    var value = IsolatedAniListCache.ReadVerified(path, profile);
                    if (value is null) throw new IOException("旧 AniList 文件不可验证，保留原文件，请恢复有效备份后重试。");
                    if (value.Binding is { } b && !b.Evidence.StartsWith("自动关联", StringComparison.Ordinal))
                    {
                        await BackupLegacyFile(root, profile, purpose, path, cancellation).ConfigureAwait(false);
                        collected.Add(new(MediaIdentityPurpose.AniListMedia, b.SourceFingerprint,
                            new("AniList", b.Kind == AniListMediaKind.Anime
                                ? "Anime"
                                : "Manga", b.MediaId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            value.CachedAtUtc, b.Evidence, false,
                            !b.Evidence.StartsWith("用户", StringComparison.Ordinal) &&
                                !b.Evidence.StartsWith("人工", StringComparison.Ordinal)));
                    }
                }
                else
                {
                    var value = IsolatedMusicBrainzCache.ReadVerified(path, profile);
                    if (value is null) throw new IOException("旧音乐文件不可验证，保留原文件，请恢复有效备份后重试。");
                    if (value.Binding is { } b)
                    {
                        await BackupLegacyFile(root, profile, purpose, path, cancellation).ConfigureAwait(false);
                        collected.Add(new(MediaIdentityPurpose.MusicRelease, b.SourceFingerprint,
                            new("MusicBrainz", "Release", b.ReleaseId), value.CachedAtUtc, "用户选择发行版 · 旧版记录"));
                    }
                }
            }
        }
        var assigned = collected.Where(x => x.SourceAnchor is not null)
            .Select(x => (x.Purpose, x.Fingerprint, x.Target)).ToHashSet();
        var legacy = collected.Where(x => x.SourceAnchor is not null ||
            !assigned.Contains((x.Purpose, x.Fingerprint, x.Target))).Distinct()
            .OrderBy(x => x.Purpose).ThenBy(x => x.Fingerprint, StringComparer.Ordinal)
            .ThenBy(x => x.Target.Id, StringComparer.Ordinal).ToArray();
        if (legacy.Length > 16384) throw new IOException("历史关联数量超出边界，原文件保留。");
        if (archived is null || !archived.SequenceEqual(legacy))
            await file.ReplaceAsync(legacy, cancellation).ConfigureAwait(false);
        initialized.Add(purpose);
        return legacy;
    }

    private async Task AssignLegacySource(string root, NativeProfileStore profile, MediaIdentityContext source,
        CancellationToken cancellation)
    {
        var file = LegacyFile(root, profile);
        var archived = file.Value;
        if (archived is null) return;
        if (archived.Length > 16384 || archived.Any(x => !LegacyValid(x)))
            throw new IOException("历史关联来源记录无效。");
        bool changed = false;
        for (var i = 0; i < archived.Length; i++)
        {
            var choice = archived[i];
            if (choice.SourceAnchor is not null || choice.Purpose != source.Anchor.Purpose ||
                choice.Fingerprint != source.Fingerprint)
                continue;
            archived[i] = choice with { SourceAnchor = source.Anchor };
            changed = true;
        }
        if (!changed) return;
        await file.ReplaceAsync(archived, cancellation).ConfigureAwait(false);
    }

    private async Task BackupLegacyFile(string root, NativeProfileStore profile, MediaIdentityPurpose purpose,
        string path, CancellationToken cancellation)
    {
        using var file = WindowsFilesystemIdentity.OpenChecked(path);
        if (file.Length is < 1 or > MediaCacheEnvelope.MaximumBytes)
            throw new IOException("旧确认文件超过既有边界，原内容保留。");
        var original = new byte[checked((int)file.Length)];
        file.ReadExactly(original);
        var key = "legacy-file-" + purpose + "-" + Path.GetFileNameWithoutExtension(path) + "-" + Sha256Hex
            .Bytes(original)[..16];
        var backup = new ProfileDataFile<byte[]>(profile, Path.Combine(root, key + ".json"),
            "legacy-file", key, MaximumBytes, "关联", persistenceProbe);
        var stored = backup.Value;
        if (stored is not null)
        {
            if (!original.SequenceEqual(stored)) throw new IOException("旧确认备份校验不一致，原内容保留。");
            return;
        }
        // Preserve the exact old envelope for a deliberate rollback. Only after
        // every choice and raw envelope is archived may remote eviction remove it.
        await backup.ReplaceAsync(original, cancellation).ConfigureAwait(false);
    }

    private static bool LegacyValid(LegacyMediaIdentityChoice choice) => choice is { Target.IsValid: true }
        && Enum.IsDefined(choice.Purpose) && Sha256Hex.IsValid(choice.Fingerprint)
        && (choice.SourceAnchor is null || choice.SourceAnchor.IsValid && choice.SourceAnchor.Purpose == choice.Purpose
            && MediaIdentityDecisionRules.Compatible(choice.SourceAnchor, choice.Target))
        && choice.ConfirmedAtUtc != default && MediaFields.Text(choice.Evidence, 1000, false);

    private ProfileDataFile<LegacyMediaIdentityChoice[]> LegacyFile(string root, NativeProfileStore profile) =>
        new(profile, Path.Combine(root, LegacyArchiveName), "legacy-confirmations", "legacy",
            MaximumBytes, "关联", persistenceProbe);

    private MediaIdentityDecisionDocument? ReadDocument(string root, NativeProfileStore profile,
        MediaIdentityAnchor anchor,
        out ProfileDataFile<MediaIdentityDecisionDocument> file)
    {
        var key = anchor.Key;
        file = new(profile, Path.Combine(root, key + ".json"), "decisions", key, MaximumBytes, "关联", persistenceProbe);
        var value = file.Value;
        if (value is not null && (!MediaIdentityDecisionRules.Valid(value) || value.Anchor != anchor))
            throw new IOException("关联决定的身份或内容不一致，原文件保留。");
        return value;
    }

    private Task<T> Run<T>(Func<string, NativeProfileStore, Task<T>> action, CancellationToken cancellation) =>
        NativeProfileAccess.RunUserDataAsync(configuration, serial, "当前环境没有可保存关联的 Profile。", "关联资料路径或身份不可用，原内容保留。",
            DirectoryName, true, default!, action, cancellation);
}
