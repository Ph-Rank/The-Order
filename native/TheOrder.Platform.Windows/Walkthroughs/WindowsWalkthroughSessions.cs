using TheOrder.Application.Playground;
using TheOrder.Domain;

namespace TheOrder.Platform.Windows;

public enum GuideLaunchAction { None, OpenReading, ChangeShortcut }

public sealed record GuideLaunchNotice(string GameId, string Title, string Message, bool Warning,
    GuideLaunchAction Action);

// Owns the companions, never a game process. Each launch gets a GuideSession
// and follows the identity chosen by the game monitor. See .Session for the
// native handoff, .Online for guide selection and .Preferences for storage.
public sealed partial class WindowsWalkthroughSessions(OfflineLibraryClient library, IWalkthroughReader reader,
    NativeConfiguration configuration, INextMoeAccess auth, IGuideFlowLayout? flowLayout = null,
    ILocalReadingLibrary? localReading = null) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly List<GuideSession> sessions = [];
    private readonly CancellationTokenSource lifetime = new();
    private long disabledGeneration;
    private bool disposed;
    private bool lightTheme;
    private int appearanceDpi = 96;

    public IWalkthroughReader Reader => reader;
    public Func<CancellationToken, Task<PlaygroundService>>? ChatFactory { get; set; }
    public Func<GameChatLine, GameChatLine>? ChatFormatter { get; set; }

    private string ChatKey(string gameId)
    {
        var entry = library.CurrentSnapshot?.Find(gameId) ?? throw new InvalidOperationException("作品已变化。");
        return PlaygroundWork.GameOverlayKeyFor(entry);
    }

    public void SetAppearance(bool light, int dpi)
    {
        dpi = Math.Clamp(dpi, 96, 384);
        lock (gate)
        {
            if (disposed || lightTheme == light && appearanceDpi == dpi) return;
            lightTheme = light;
            appearanceDpi = dpi;
            foreach (var session in sessions) session.SetAppearance(light, dpi);
        }
    }

    internal string? ComponentDirectoryForTest { get; init; }
    internal TimeSpan PreparationTimeout { get; init; } = TimeSpan.FromSeconds(15);
    private string ComponentDirectory => ComponentDirectoryForTest ??
        Path.Combine(AppContext.BaseDirectory, "guide-overlay");

    private string ProfileRoot() => NativeProfileAccess.Validate(configuration);

    private readonly Dictionary<string, GuideLaunchNotice> notices = new(StringComparer.Ordinal);
    private GuideLaunchNotice? notice;

    public GuideLaunchNotice? Notice
    {
        get { lock (gate) return notice; }
    }

    public GuideLaunchNotice? NoticeFor(string gameId)
    {
        lock (gate) return notices.GetValueOrDefault(gameId);
    }

    private void Report(string gameId, string message, bool warning = false, GuideLaunchAction? action = null)
    {
        lock (gate)
        {
            var title = library.CurrentSnapshot?.Find(gameId)?.Name ?? "";
            var next = new GuideLaunchNotice(gameId, title, message, warning, action ??
                (warning ? GuideLaunchAction.OpenReading : GuideLaunchAction.None));
            if (notices.GetValueOrDefault(gameId) == next) return;
            notices[gameId] = notice = next;
        }
    }

    public async Task<OpenGameGuide?> PrepareForGameAsync(string gameId, CancellationToken cancellation)
    {
        long generation, disabled;
        string work;
        bool needsAvailability;
        lock (gate)
        {
            if (disposed || !Enabled || library.CurrentSnapshot?.Find(gameId) is not { } entry)
                return null;
            work = entry.Metadata?.Id ?? "";
            generation = auth.AuthContext.Generation;
            disabled = disabledGeneration;
            needsAvailability = ChatFactory is null;
        }
        // Chat makes the assistant useful even if the catalog is unreachable. In that case
        // query guides in the session after admission, never on the game's critical path.
        (WalkthroughPage Page, string? Warning)? first = needsAvailability
            ? await FirstPageAsync(work, cancellation).ConfigureAwait(false) : null;
        var preparedAt = Environment.TickCount64;
        bool used = false;
        return Open;

        IGameGuideLaunchPlan? Open(LaunchSnapshot snapshot)
        {
            lock (gate)
            {
                if (used || snapshot.Game.GameId != gameId) return null;
                used = true;
                if (disposed || !Enabled || disabled != disabledGeneration || cancellation.IsCancellationRequested
                    || auth.AuthContext.Generation != generation || Environment.TickCount64 - preparedAt >= 120000
                    || library.CurrentSnapshot?.Find(gameId) is not { } entry || (entry.Metadata?.Id ?? "") != work)
                    return null;

                var files = LocalFiles(gameId);
                if (ChatFactory is null && first?.Page.Items.IsEmpty != false && files.Guides.IsEmpty &&
                    files.Notes.IsEmpty)
                {
                    Report(gameId, first?.Warning ?? "此作品暂无网络攻略。", true);
                    return null;
                }
                if (sessions.Count >= 16)
                {
                    Report(gameId, "当前攻略会话过多，未启用本次攻略快捷键。", true);
                    return null;
                }
                try
                {
                    var session = new GuideSession(this, snapshot, entry.Name, work, generation, files);
                    sessions.Add(session);
                    Report(gameId, "正在准备游戏内阅读…");
                    // Do not run transport/credential work under the process admission lock.
                    Track(first is null && CatalogIds.IsNextMoe(work)
                        ? Task.Run(() => LoadAsync(session, first))
                        : LoadAsync(session, first));
                    return session;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Report(gameId, "攻略显示组件未能准备，本次未启用攻略快捷键；请检查程序安装。", true);
                    return null;
                }
            }
        }
    }

    private void ReportReady(GuideSession session)
    {
        lock (gate)
        {
            if (!Current(session) || !IsLatest(session)) return;
            var key = WindowsGuideHotkeys.Label(VirtualKey);
            if (session.KeyStatus == 2)
                Report(session.GameId, $"{key} 已被其他程序占用。", true, GuideLaunchAction.ChangeShortcut);
            else if (session.KeyStatus == 3)
                Report(session.GameId, "助手快捷键尚未连接。", true);
            else if (session.Warning is { } warning)
                Report(session.GameId, warning, true);
            else if (session.ReadFailure is { } failure)
                Report(session.GameId, session.KeyStatus == 1 && session.Chat is not null
                    ? $"{failure} 按 {key} 可打开对话。"
                    : failure, true);
            else if (session.HasDocument || session.Chat is not null)
                Report(session.GameId, session.KeyStatus == 1 ? $"按 {key} 显示或隐藏游戏内助手。"
                    : session.HasDocument ? "攻略已载入，正在等待游戏显示连接…" : "正在等待游戏显示连接…");
        }
    }

    private bool IsLatest(GuideSession session) => sessions.LastOrDefault(s => s.GameId == session.GameId) == session;

    // Chat also calls this off the timer thread. The session token follows both
    // owner shutdown and removal; don't enumerate the UI-owned list from here.
    private bool Current(GuideSession session) => !disposed && !session.Token.IsCancellationRequested
        && auth.AuthContext.Generation == session.AuthGeneration
        && library.CurrentSnapshot?.Find(session.GameId) is { } game && (game.Metadata?.Id ?? "") == session.WorkId;

    // Called by the low-frequency launch timer. The monitor alone identifies a
    // launcher handoff. A reader may finish independently of the running game.
    public void Tick(LaunchStatus? launch = null)
    {
        lock (gate)
        {
            if (disposed) return;
            foreach (var session in sessions.ToArray())
            {
                CaptureReadingPosition(session);
                CaptureOverlayPage(session);
                if (!KeepAttached(session, launch))
                {
                    sessions.Remove(session);
                    session.Dispose();
                }
                else if (session.Pid != 0)
                    ReadCompanion(session);
            }
            QueueReadingSave();
        }
    }

    private static readonly TimeSpan AttachmentGrace = TimeSpan.FromSeconds(30);

    private bool KeepAttached(GuideSession session, LaunchStatus? launch)
    {
        if (!Current(session))
        {
            if (IsLatest(session))
                Report(session.GameId, auth.AuthContext.Generation != session.AuthGeneration
                    ? "登录状态已变化，本次攻略会话已结束；下次启动游戏时会重新准备。"
                    : "作品关联已变化，本次攻略会话已结束；下次启动游戏时会重新准备。", true);
            return false;
        }

        if (launch?.Snapshot?.OperationId != session.Snapshot.OperationId) launch = null;
        if (launch?.Current is { } process &&
            launch.Tracking is ProcessTrackingState.RunningConfirmed or ProcessTrackingState.RunningLimited)
        {
            try
            {
                session.AttachObserved(process);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or
                System.ComponentModel.Win32Exception)
            {
                session.Warning = "攻略未能连接当前游戏进程，可先在网络攻略中阅读。";
                Report(session.GameId, session.Warning, true);
            }
        }
        if (session.Pid == 0)
        {
            if (DateTimeOffset.UtcNow - session.CreatedAt < AttachmentGrace) return true;
            Report(session.GameId, "未能关联正在运行的游戏，本次攻略会话已结束；可先在网络攻略中阅读。", true);
            return false;
        }

        // The process can exit just before the monitor publishes ObservingHandoff.
        if (Alive(session.Pid, session.Created)) return true;
        bool transitioning = launch?.Tracking is ProcessTrackingState.ObservingHandoff or
            ProcessTrackingState.Attaching or ProcessTrackingState.RunningConfirmed or ProcessTrackingState.RunningLimited;
        if (transitioning && DateTimeOffset.UtcNow - session.AttachedAt < AttachmentGrace) return true;
        if (IsLatest(session)) Report(session.GameId, "本次游戏内助手已结束。");
        return false;
    }

    private void ReadCompanion(GuideSession session)
    {
        var view = session.View;
        view.Write(GuideHeader.HostPulse, Environment.TickCount64);
        session.Chat?.Tick(view.ReadInt32(GuideHeader.Visible) != 0 &&
            view.ReadInt32(GuideHeader.Channel) == OverlayChannel.Chat);
        var request = (GuideRequest)view.ReadInt32(GuideHeader.Command);
        if (request != GuideRequest.None)
        {
            int argument = view.ReadInt32(GuideHeader.Argument);
            view.Write(GuideHeader.Command, 0);
            Track(HandleRequestAsync(session, request, argument));
        }

        // Zero also means loss of focus. Keep the last result while Game Tools is open.
        int status = view.ReadInt32(GuideHeader.Status);
        if (status == 0 || status == session.KeyStatus) return;
        session.KeyStatus = status;
        ReportReady(session);
    }

    private Task HandleRequestAsync(GuideSession session, GuideRequest request, int argument)
    {
        if (request == GuideRequest.SelectGuide) return SelectAsync(session, argument);
        if (request == GuideRequest.ChangeChannel) return ChangeChannelAsync(session, argument);
        if (!OverlayChannel.IsDocument(session.Channel)) return Task.CompletedTask;

        return request switch
        {
            GuideRequest.SelectFile => ReadLocalAsync(session, argument, 0, restore: true),
            GuideRequest.OpenPage => ReadLocalAsync(session, session.LocalIndex, argument),
            GuideRequest.TurnPage when argument is -1 or 1 => ReadLocalAsync(session, session.LocalIndex,
                session.LocalPagePositions[session.Channel] + argument, startProgress: argument < 0 ? 1 : 0),
            _ => Task.CompletedTask
        };
    }

    private static bool Alive(int pid, long created) => WindowsProcess.Presence(pid, created) == ProcessPresence.Active;

    // The session lock owns fire-and-forget work, including tasks from sessions that have since closed.
    private readonly List<Task> pending = [];

    private void Track(Task task)
    {
        pending.RemoveAll(static t => t.IsCompletedSuccessfully || t.IsCanceled);
        if (!task.IsCompletedSuccessfully && !task.IsCanceled) pending.Add(task);
    }

    public async ValueTask DisposeAsync()
    {
        Task[] drain;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            foreach (var session in sessions)
            {
                CaptureReadingPosition(session);
                CaptureOverlayPage(session);
                session.Dispose();
            }
            sessions.Clear();
            drain = pending.ToArray();
            pending.Clear();
        }
        try
        {
            await Task.WhenAll(drain).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            lifetime.Dispose();
            await SaveReadingPositionsAsync().ConfigureAwait(false);
        }
    }
}
