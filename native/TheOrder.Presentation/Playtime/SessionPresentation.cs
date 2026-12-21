using TheOrder.Domain;

namespace TheOrder.Presentation;

public readonly struct SessionPresentation(LibraryEntry? entry, long? seconds, string state,
    bool canPause, bool canResume)
{
    public string Title => entry?.Name ?? (seconds is null ? UiText.Get("当前没有游玩会话") : UiText.Get("当前游戏"));
    public string State => state;
    public bool CanPause => canPause;
    public bool CanResume => canResume;
    public string Duration => seconds is null ? "" : UiText.Get("本次已确认 ") + Format(seconds.Value);
    public string History => entry is null
        ? ""
        : UiText.Format($"历史累计 {Format(entry.EffectivePlaySeconds)} · 游玩 {entry.PlayCount} 次");

    public static SessionPresentation From(SessionEngineSnapshot? snapshot, LibrarySnapshot? library, bool canMutate)
    {
        if (snapshot?.Session is not { Native: { } n } session)
            return new(null, null, "", false, false);
        var state = n.Lifecycle switch
        {
            _ when snapshot.Error is not null => UiText.Get("记录保存或验证失败，计时已冻结"),
            SessionLifecycle.Completed when n.AwaitingRecordingMinimum => UiText.Get("本次未满 5 分钟，未计入游玩历史"),
            SessionLifecycle.Completed => UiText.Get("已确认游戏退出"),
            SessionLifecycle.Incomplete => UiText.Get("上次会话未能确认完整结束"),
            SessionLifecycle.RecoveryPending => UiText.Get("会话已保存，等待下次恢复"),
            _ when n.UserPaused => UiText.Get("计时已暂停；游戏可能仍在运行"),
            _ when snapshot.Tracking == SessionTracking.CurrentProcessOnly => UiText.Get("追踪受限：仅观察当前进程"),
            _ when snapshot.Tracking != SessionTracking.LaunchScope => UiText.Get("追踪受限：当前进程状态未确认"),
            _ when snapshot.Timing == SessionTiming.Running => UiText.Get("正在游玩"),
            _ => UiText.Get("正在核验游戏状态；暂未继续计时")
        };
        if (n.UserPaused && !n.IsTerminal && snapshot.Tracking != SessionTracking.LaunchScope)
            state += UiText.Get(" · 追踪受限");
        bool active = canMutate && !n.IsTerminal && n.Lifecycle == SessionLifecycle.Open;
        return new(library?.Find(n.GameId), session.Seconds, state, active && !n.UserPaused, active && n.UserPaused);
    }

    private static string Format(long seconds) => $"{seconds / 3600}:{seconds % 3600 / 60:00}:{seconds % 60:00}";
}

public sealed class WindowLifetime
{
    public bool TrayAvailable { get; set; }
    public bool Hidden { get; private set; }
    public string? Error { get; private set; }

    public bool CloseToTray()
    {
        if (!TrayAvailable)
        {
            Error = UiText.Get("托盘不可用：关闭窗口会按正常流程退出 The Order，先处理草稿并保存游玩记录。");
            return false;
        }
        Hidden = true;
        return true;
    }

    public void Show() => Hidden = false;
}
