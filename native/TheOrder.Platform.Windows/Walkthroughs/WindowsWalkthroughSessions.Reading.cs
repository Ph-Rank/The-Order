using System.Collections.Immutable;

namespace TheOrder.Platform.Windows;

public sealed partial class WindowsWalkthroughSessions
{
    public int SourceFor(string gameId)
    {
        lock (gate) return preferences.Sources.GetValueOrDefault(gameId);
    }

    public LocalReadingFiles LocalFiles(string gameId)
    {
        var entry = library.CurrentSnapshot?.Find(gameId);
        if (entry is null || localReading is null) return new([], []);
        var files = localReading.Find(entry);
        lock (gate)
            return files with
            {
                Notes = files.Notes.AddRange((preferences.Notes.GetValueOrDefault(gameId) ?? [])
                    .Select(path => new LocalReadingFile(path, Path.GetFileName(path), "note")))
                    .DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToImmutableArray()
            };
    }

    public LocalDocumentSession CreateDocumentReader() => new(localReading);

    public async Task RefreshLocalFilesAsync(string gameId, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Task[] refresh;
        lock (gate)
        {
            var files = LocalFiles(gameId);
            var active = sessions.Where(s => Current(s) && s.GameId == gameId).ToArray();
            foreach (var session in active) session.RefreshLocal(files);
            refresh = active.Select(s => ChangeChannelAsync(s, s.Channel)).ToArray();
        }
        await Task.WhenAll(refresh).ConfigureAwait(false);
    }

    private Task ChangeChannelAsync(GuideSession session, int channel)
    {
        lock (gate)
        {
            if (!Current(session) || channel is < OverlayChannel.Network or > OverlayChannel.Chat ||
                (channel == OverlayChannel.Chat && session.Chat is null))
                return Task.CompletedTask;
            CaptureReadingPosition(session);
            session.Channel = channel;
            session.ReaderRevision++;
            session.ReadingPositionKey = null;
            session.View.Write(GuideHeader.Channel, channel);
            if (channel == OverlayChannel.Chat) return Task.CompletedTask;
            if (channel != OverlayChannel.Notes) session.View.Write(GuideHeader.GuideChannel, channel);
            if (channel == OverlayChannel.Network)
            {
                session.Write(session.NetworkDocument ?? new(session.Title, "此作品暂无网络攻略。可选择本地攻略或说明文件。"));
                return Task.CompletedTask;
            }
            var choices = channel == OverlayChannel.Local ? session.Local.Guides : session.Local.Notes;
            int index = LastReadingIndex(session.GameId, channel, choices);
            return ReadLocalAsync(session, Math.Max(0, index), 0, restore: true);
        }
    }

    private async Task ReadLocalAsync(GuideSession session, int fileIndex, int pageIndex, bool restore = false,
        float startProgress = 0)
    {
        long revision;
        int channel;
        ImmutableArray<LocalReadingFile> files;
        lock (gate)
        {
            if (!Current(session) || !OverlayChannel.IsDocument(session.Channel)) return;
            channel = session.Channel;
            files = channel == OverlayChannel.Local ? session.Local.Guides : session.Local.Notes;
            if (fileIndex < 0 || fileIndex >= Math.Max(1, files.Length) || pageIndex is < 0 or > 2000)
                return;
            CaptureReadingPosition(session);
            revision = ++session.ReaderRevision;
            session.LocalIndex = fileIndex;
            session.ReadingPositionKey = null;
            string status = !files.IsEmpty ? "正在读取…" : channel == OverlayChannel.Local
                ? "尚未选择本地攻略。请在游戏工具 → 本地攻略中添加文件。"
                : "尚未选择说明文件。请在游戏工具 → 说明文件中添加文件。";
            Write(null, 0, status);
        }
        if (files.IsEmpty || localReading is null) return;
        try
        {
            using var lease = await session.Reader.EnterAsync(session.Token).ConfigureAwait(false);
            if (session.Token.IsCancellationRequested) return;
            lock (gate)
            {
                if (!Current(session) || session.ReaderRevision != revision) return;
            }
            var file = files[fileIndex];
            string key = PositionKey(session.GameId, channel, file.Path);
            LocalReadingPosition? saved;
            lock (gate) saved = restore ? preferences.Positions.GetValueOrDefault(key) : null;
            var document = await session.Reader.OpenAsync(file, session.Token).ConfigureAwait(false);
            if (saved is not null) pageIndex = Math.Min(saved.Page, document.PageCount - 1);
            if (pageIndex >= document.PageCount)
                throw new InvalidDataException("此页不存在，请选择有效页码。");
            var page = await document.PageAsync(pageIndex, session.Token).ConfigureAwait(false);
            lock (gate)
            {
                if (!Current(session) || revision != session.ReaderRevision || channel != session.Channel) return;
                Write(page, document.PageCount, document.Notice,
                    saved?.Progress ?? startProgress, saved?.Zoom ?? 1);
                session.LocalPagePositions[channel] = pageIndex;
                StorePosition(key, pageIndex, saved?.Progress ?? startProgress, saved?.Zoom ?? 1, touch: true);
                session.ReadingPositionKey = key;
                session.ReadFailure = null;
                ReportReady(session);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (gate)
                if (Current(session) && revision == session.ReaderRevision && channel == session.Channel)
                    Write(null, 0, error is InvalidDataException
                        ? error.Message
                        : "文件无法读取，可能已移动、已加密或格式损坏。原文件保持不变，可选择其他文件。");
        }
        void Write(ReadingPage? page, int count, string notice, float progress = 0, float zoom = 1)
        {
            var reading = new GuideLocalReading(channel, files.Select(f => f.Name).ToImmutableArray(), fileIndex,
                pageIndex, count, page, notice, !session.Guides.IsEmpty, !session.Local.Guides.IsEmpty,
                !session.Local.Notes.IsEmpty, progress, zoom);
            session.Write(new(session.Title, Reading: reading));
        }
    }
}
