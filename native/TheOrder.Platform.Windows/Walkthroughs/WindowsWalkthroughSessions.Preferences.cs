using System.Text.Json;

namespace TheOrder.Platform.Windows;

public sealed partial class WindowsWalkthroughSessions
{
    public bool Enabled => preferences.Enabled;
    public int VirtualKey => preferences.VirtualKey;
    public bool CanConfigure { get; private set; } = true;
    private const string PreferenceName = "native-guide-overlay-v1.json";
    private const int PreferenceLimit = 2 * 1024 * 1024;

    private sealed record Preference(int Version, Guid ProfileId, Guid StoreId, bool Enabled, int VirtualKey)
    {
        public bool CustomShortcut { get; init; }
        public Dictionary<string, int> Sources { get; init; } = [];
        public Dictionary<string, string[]> Notes { get; init; } = [];
        public Dictionary<string, LocalReadingPosition> Positions { get; init; } = [];
        public Dictionary<string, OverlayPagePreference> LastPages { get; init; } = [];
        public string[]? LastChatPages { get; init; }
    }

    // One writer. Sources and notes change by replacement after commit. Live positions
    // and pages change under gate; copy only those two collections for a disk snapshot.
    private Preference preferences = new(1, default, default, true, WindowsGuideHotkeys.DefaultKey)
    {
        CustomShortcut = true
    };
    private string? preferenceHash;
    private readonly SemaphoreSlim preferenceGate = new(1, 1);

    public string Message => !CanConfigure ? "攻略显示设置无法安全读取，原文件已保留；网络攻略仍可阅读。"
        : Enabled ? $"游戏内阅读：{WindowsGuideHotkeys.Label(VirtualKey)} 显示或隐藏" : "已关闭游戏内阅读与对话。";

    public Task InitializeAsync() => Task.Run(() =>
    {
        var root = ProfileRoot();
        using var held = WindowsPathPins.DirectoryChain(root);
        try
        {
            var path = Path.Combine(root, PreferenceName);
            if (ProfilePreferencesFile.ReadBytes(path, PreferenceLimit) is not { } bytes) return;
            var saved = JsonSerializer.Deserialize<Preference>(bytes) ?? throw new InvalidDataException();
            int key = saved.CustomShortcut ? saved.VirtualKey : WindowsGuideHotkeys.FromLegacy(saved.VirtualKey);
            if (configuration.Profile is not { } profile || saved.Version != 1
                || saved.ProfileId != profile.Manifest.ProfileId || saved.StoreId != profile.Manifest.StoreId
                || !WindowsGuideHotkeys.IsSupported(key) || saved.Sources?.Count > 512
                || saved.Sources?.Any(p => p.Key.Length > 200 ||
                    p.Value is not (OverlayChannel.Network or OverlayChannel.Local)) == true)
                throw new InvalidDataException();
            ValidateNotes(saved.Notes ?? []);
            ValidateReadingPositions(saved.Positions ?? []);
            var pages = saved.LastPages ?? [];
            ValidateOverlayPages(pages);
            if (saved.LastChatPages is { } chatPages)
            {
                if (chatPages.Length > 512 || chatPages.Any(g => g is not { Length: >= 1 and <= 200 }) ||
                    chatPages.Distinct(StringComparer.Ordinal).Count() != chatPages.Length)
                    throw new InvalidDataException();
                foreach (string game in chatPages)
                    pages[game] = new(OverlayChannel.Chat, pages.GetValueOrDefault(game)?.Graph ?? true);
            }
            preferenceHash = Sha256Hex.Bytes(bytes);
            lock (gate)
                ApplyPreferences(saved with
                {
                    VirtualKey = key,
                    CustomShortcut = true,
                    Sources = saved.Sources ?? [],
                    Notes = saved.Notes ?? [],
                    Positions = saved.Positions ?? [],
                    LastPages = pages,
                    LastChatPages = null
                });
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or
            UnauthorizedAccessException)
        {
            preferences = preferences with { Enabled = false };
            CanConfigure = false;
        }
    });

    public (bool Available, string Message) CheckShortcut(int virtualKey)
    {
        lock (gate)
        {
            if (Enabled && virtualKey == VirtualKey && sessions.Any(s => s.View.ReadInt32(GuideHeader.Status) == 1))
                return (true, WindowsGuideHotkeys.Label(virtualKey) + " 正由游戏内助手使用。");
        }
        return WindowsGuideHotkeys.Check(virtualKey);
    }

    public async Task ConfigureAsync(bool enabled, int virtualKey)
    {
        if (!CanConfigure || !WindowsGuideHotkeys.IsSupported(virtualKey))
            throw new GuideHotkeyUnavailableException("请录入字母、数字、F1–F11 或符号键，可搭配 Ctrl、Shift、Alt；系统及翻页按键不可用。");
        using var preferenceGateLease = await SemaphoreLease.EnterAsync(preferenceGate).ConfigureAwait(false);
        if (enabled || virtualKey != VirtualKey)
        {
            var availability = CheckShortcut(virtualKey);
            if (!availability.Available)
                throw new GuideHotkeyUnavailableException(availability.Message);
        }
        await PersistPreferencesAsync(preferences with { Enabled = enabled, VirtualKey = virtualKey })
            .ConfigureAwait(false);
    }

    internal void Configure(bool enabled, int virtualKey)
    {
        if (!WindowsGuideHotkeys.IsSupported(virtualKey))
            throw new ArgumentOutOfRangeException(nameof(virtualKey));
        lock (gate)
            ApplyPreferences(preferences with { Enabled = enabled, VirtualKey = virtualKey });
    }

    private void ApplyPreferences(Preference next)
    {
        var prior = preferences;
        preferences = next;
        if (prior.Enabled && !Enabled)
        {
            disabledGeneration++;
            foreach (var session in sessions) session.Dispose();
            sessions.Clear();
            notices.Clear();
            notice = null;
        }
        else if (Enabled && prior.VirtualKey != VirtualKey)
        {
            foreach (var session in sessions)
            {
                session.KeyStatus = 0;
                session.View.Write(GuideHeader.Hotkey, VirtualKey);
                // The host will recheck the new key on the next foreground probe.
                session.View.Write(GuideHeader.Status, 0);
                Report(session.GameId, "快捷键已更新，切回游戏后检查连接。");
            }
        }
    }

    private Task PersistPreferencesAsync(Preference next, string? sourceFor = null) =>
        NativeProfileAccess.PinnedAsync(configuration, async root =>
        {
            if (configuration.Profile is not { } profile)
                throw new InvalidOperationException();
            var target = Path.Combine(root, PreferenceName);
            long revision;
            Preference snapshot;
            lock (gate)
            {
                revision = positionRevision;
                var pages = new Dictionary<string, OverlayPagePreference>(next.LastPages);
                if (sourceFor is not null)
                    SetOverlayPage(pages, sourceFor, next.Sources.GetValueOrDefault(sourceFor));
                // Legacy files can have channel 3 in LastPages too. Only transfer
                // what fits in the optional field; leave any overflow where it was.
                var chat = pages.Where(p => p.Value.Channel == OverlayChannel.Chat && p.Key.Length != 0).Select(p => p.Key)
                    .TakeLast(512).ToArray();
                foreach (var id in chat) pages.Remove(id);
                snapshot = next with
                {
                    ProfileId = profile.Manifest.ProfileId,
                    StoreId = profile.Manifest.StoreId,
                    Positions = new(next.Positions),
                    LastPages = pages,
                    LastChatPages = chat
                };
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
            if (bytes.Length > PreferenceLimit) throw new InvalidDataException("说明文件设置超过容量限制。");
            await WindowsAtomicFile.WriteAsync(target, bytes, stage =>
            {
                if (stage != PersistenceStage.BeforeReplace) return Task.CompletedTask;
                profile.ValidateAccess();
                var old = ProfilePreferencesFile.ReadBytes(target, PreferenceLimit);
                if ((old is null ? null : Sha256Hex.Bytes(old)) != preferenceHash)
                    throw new IOException("阅读设置已在外部改变，请重新启动 The Order 后再保存。");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            preferenceHash = Sha256Hex.Bytes(bytes);
            lock (gate)
            {
                if (sourceFor is not null)
                    SetOverlayPage(next.LastPages, sourceFor, next.Sources.GetValueOrDefault(sourceFor));
                ApplyPreferences(next);
                savedPositionRevision = revision;
            }
            return true;
        });

    private static void ValidateNotes(Dictionary<string, string[]> notes)
    {
        if (notes.Count > 512) throw new InvalidDataException("说明文件记录过多。");
        foreach (var pair in notes)
        {
            if (pair.Key.Length > 200 || pair.Value is null || pair.Value.Length > 20 ||
                pair.Value.Distinct(StringComparer.OrdinalIgnoreCase).Count() != pair.Value.Length)
                throw new InvalidDataException("说明文件记录无效。");
            foreach (var path in pair.Value)
            {
                if (path is null) throw new InvalidDataException("说明文件路径无效。");
                TheOrder.Domain.LibraryEntry.ValidateLocalPath(path);
                if (!LocalDocuments.Supports(path)) throw new InvalidDataException("说明文件类型不受支持。");
            }
        }
    }

    public async Task ConfigureNotesAsync(string gameId, IEnumerable<string> paths)
    {
        if (!CanConfigure || library.CurrentSnapshot?.Find(gameId) is null)
            throw new InvalidOperationException("作品已变化。");
        using (await SemaphoreLease.EnterAsync(preferenceGate).ConfigureAwait(false))
        {
            var notes = new Dictionary<string, string[]>(preferences.Notes);
            var chosen = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (chosen.Length == 0) notes.Remove(gameId);
            else notes[gameId] = chosen;
            ValidateNotes(notes);
            await PersistPreferencesAsync(preferences with { Notes = notes }).ConfigureAwait(false);
        }
        await RefreshLocalFilesAsync(gameId, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task ConfigureSourceAsync(string gameId, int source)
    {
        if (!CanConfigure || source is not (OverlayChannel.Network or OverlayChannel.Local) ||
            library.CurrentSnapshot?.Find(gameId) is null)
            throw new InvalidOperationException("作品或攻略设置已变化。");
        Task[] refresh;
        using (await SemaphoreLease.EnterAsync(preferenceGate).ConfigureAwait(false))
        {
            if (SourceFor(gameId) == source) return;
            var sources = new Dictionary<string, int>(preferences.Sources);
            if (source == OverlayChannel.Network) sources.Remove(gameId);
            else sources[gameId] = source;
            if (sources.Count > 512) throw new InvalidDataException("攻略来源偏好过多。");
            await PersistPreferencesAsync(preferences with { Sources = sources }, gameId).ConfigureAwait(false);
            lock (gate)
                refresh = sessions.Where(s => s.GameId == gameId).Select(s => ChangeChannelAsync(s, source)).ToArray();
        }
        await Task.WhenAll(refresh).ConfigureAwait(false);
    }
}
