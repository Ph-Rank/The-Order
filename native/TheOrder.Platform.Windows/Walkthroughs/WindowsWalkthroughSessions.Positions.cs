using System.Collections.Immutable;

namespace TheOrder.Platform.Windows;

public sealed record OverlayPagePreference(int Channel, bool Graph);

public sealed partial class WindowsWalkthroughSessions
{
    private long positionRevision, savedPositionRevision;
    private Task positionSave = Task.CompletedTask;
    private DateTimeOffset lastPositionSave;

    private static void ValidateOverlayPages(Dictionary<string, OverlayPagePreference> pages)
    {
        if (pages.Count > 512 || pages.Any(p => p.Key.Length > 200 || p.Value is null ||
            p.Value.Channel is < OverlayChannel.Network or > OverlayChannel.Chat))
            throw new InvalidDataException("阅读页面记录无效。");
    }

    public OverlayPagePreference? LastOverlayPage(string gameId)
    {
        lock (gate) return preferences.LastPages.GetValueOrDefault(gameId);
    }

    private int InitialOverlayPage(GuideSession session)
    {
        bool hasLocal = !session.Local.Guides.IsEmpty;
        if (hasLocal && SourceFor(session.GameId) == OverlayChannel.Local) return OverlayChannel.Local;
        if (!session.Guides.IsEmpty) return OverlayChannel.Network;
        if (hasLocal) return OverlayChannel.Local;
        if (!session.Local.Notes.IsEmpty) return OverlayChannel.Notes;
        return session.Chat is null ? OverlayChannel.Network : OverlayChannel.Chat;
    }

    private void CaptureOverlayPage(GuideSession session)
    {
        bool visible = session.View.ReadInt32(GuideHeader.Visible) != 0;
        if (visible || session.View.ReadInt32(GuideHeader.EverOpened) != 0) session.WasVisible = true;
        if (!session.WasVisible) return;
        int channel = session.View.ReadInt32(GuideHeader.Channel);
        if (channel is < OverlayChannel.Network or > OverlayChannel.Chat) return;
        if (SetOverlayPage(preferences.LastPages, session.GameId, channel, session.View.ReadInt32(GuideHeader.Graph) != 0))
            positionRevision++;
    }

    private static bool SetOverlayPage(Dictionary<string, OverlayPagePreference> pages, string gameId,
        int channel, bool? graph = null)
    {
        var previous = pages.GetValueOrDefault(gameId);
        var page = new OverlayPagePreference(channel, graph ?? previous?.Graph ?? true);
        if (previous == page) return false;
        if (pages.Count >= 512)
        {
            // Older readers store guide and chat pages separately, each with its
            // own 512-entry limit. Moving between the two can also fill a bucket.
            bool chat = channel == OverlayChannel.Chat;
            var bucket = pages.Where(p => p.Key != gameId && (p.Value.Channel == OverlayChannel.Chat) == chat);
            if (bucket.Count() >= 512)
                pages.Remove(bucket.First().Key);
            else if (previous is null) pages.Remove(pages.Keys.First());
        }
        pages[gameId] = page;
        return true;
    }

    private static string PositionKey(string game, int channel, string path) =>
        game + "/" + channel + "/" + Sha256Hex.Utf8(Path.GetFullPath(path).ToUpperInvariant());

    private static void ValidateReadingPositions(Dictionary<string, LocalReadingPosition> positions)
    {
        if (positions.Count > 1024 ||
            positions.Any(p => p.Key.Length > 280 || p.Value is null || p.Value.Page is < 0 or > 1999 ||
                !float.IsFinite(p.Value.Progress) || p.Value.Progress is < 0 or > 1 ||
                !float.IsFinite(p.Value.Zoom) || p.Value.Zoom is < .6f or > 4 || p.Value.At < 0))
            throw new InvalidDataException("阅读位置记录无效。");
    }

    public LocalReadingPosition? ReadingPosition(string gameId, int channel, string path)
    {
        lock (gate)
            return preferences.Positions.GetValueOrDefault(PositionKey(gameId, channel, path));
    }

    public string? LastReadingFile(string gameId, int channel, ImmutableArray<LocalReadingFile> files)
    {
        lock (gate)
        {
            int index = LastReadingIndex(gameId, channel, files);
            return index < 0 ? null : files[index].Path;
        }
    }

    private int LastReadingIndex(string gameId, int channel, ImmutableArray<LocalReadingFile> files)
    {
        int index = -1;
        long latest = long.MinValue;
        for (int i = 0; i < files.Length; i++)
        {
            string key = PositionKey(gameId, channel, files[i].Path);
            if (!preferences.Positions.TryGetValue(key, out var position) || position.At <= latest)
                continue;
            index = i;
            latest = position.At;
        }
        return index;
    }

    public void RememberReadingPosition(string gameId, int channel, string path, int page, float progress,
        float zoom, bool touch = false)
    {
        if (!OverlayChannel.IsDocument(channel) || page is < 0 or > 1999 || !float.IsFinite(progress) || !float.IsFinite(zoom))
            return;
        lock (gate)
        {
            if (disposed || !CanConfigure) return;
            var entry = library.CurrentSnapshot?.Find(gameId);
            if (entry is null) return;
            var allowed = channel == OverlayChannel.Local
                ? entry.GuidePaths
                : (preferences.Notes.GetValueOrDefault(gameId) ?? []).ToImmutableArray();
            if (!allowed.Any(p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(path),
                StringComparison.OrdinalIgnoreCase)))
                return;
            StorePosition(PositionKey(gameId, channel, path), page, progress, zoom, touch);
        }
    }

    private void StorePosition(string key, int page, float progress, float zoom, bool touch = false)
    {
        progress = MathF.Round(Math.Clamp(progress, 0, 1), 4);
        zoom = MathF.Round(Math.Clamp(zoom, .6f, 4), 3);
        var positions = preferences.Positions;
        var previous = positions.GetValueOrDefault(key);
        if (!touch && previous is not null && previous.Page == page && previous.Progress == progress &&
            previous.Zoom == zoom)
            return;
        if (positions.Count >= 1024 && previous is null)
            positions.Remove(positions.MinBy(p => p.Value.At).Key);
        positions[key] = new(page, progress, zoom, DateTimeOffset.UtcNow.UtcTicks);
        positionRevision++;
    }

    private void CaptureReadingPosition(GuideSession session)
    {
        // Layout 4 acknowledges a local page. Discard scroll feedback from a previous document.
        if (session.ReadingPositionKey is not { } key ||
            session.View.ReadInt32(GuideHeader.ReaderAck) != session.WrittenSequence ||
            session.View.ReadInt32(GuideHeader.LayoutMode) != 4)
            return;
        int page = session.LocalPagePositions[session.Channel];
        int measuredPage = session.View.ReadInt32(GuideHeader.ReadingFirst);
        int maximum = session.View.ReadInt32(GuideHeader.VisibleStage);
        int offset = session.View.ReadInt32(GuideHeader.ScrollY);
        int zoom = session.View.ReadInt32(GuideHeader.FlowZoom);
        if (page != measuredPage || maximum < 0 || offset < 0 || zoom is < 600 or > 4000) return;
        StorePosition(key, page, maximum > 0 ? (float)offset / maximum : 0, zoom / 1000f);
    }

    private void QueueReadingSave()
    {
        if (!CanConfigure || configuration.Profile is null || savedPositionRevision == positionRevision ||
            !positionSave.IsCompleted || DateTimeOffset.UtcNow - lastPositionSave < TimeSpan.FromSeconds(2))
            return;
        lastPositionSave = DateTimeOffset.UtcNow;
        positionSave = SaveReadingPositionsAsync();
    }

    private async Task SaveReadingPositionsAsync()
    {
        if (!CanConfigure || configuration.Profile is null) return;
        using var preferenceGateLease = await SemaphoreLease.EnterAsync(preferenceGate).ConfigureAwait(false);
        try
        {
            lock (gate)
                if (savedPositionRevision == positionRevision) return;
            await PersistPreferencesAsync(preferences).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidDataException or
                NativeProfileException)
        { /* Retain the prior atomic settings file; retry on the next reading change. */ }
    }
}
