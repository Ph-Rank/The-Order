using System.ComponentModel;
using TheOrder.Domain;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class StatusPage
{
    private string? lastAudioError, lastStatisticsError;

    // Notices follow the window even when the status page is off screen.
    private void Observe(INotifyPropertyChanged source, PropertyChangedEventHandler handler)
    {
        source.PropertyChanged += handler;
        shell.Lifetime.Register(() => source.PropertyChanged -= handler);
    }

    internal void ObserveWorkspace(FilesViewModel files, StatisticsViewModel statistics, OnlineViewModel online)
    {
        Observe(files, OnFilesStatus);
        Observe(statistics, OnStatisticsStatus);
        Observe(shell.Settings.NextMoe, OnNextMoeStatus);
        Observe(online, (_, e) =>
        {
            if (e.PropertyName == nameof(OnlineViewModel.CatalogReminder)) RefreshCatalogStatus(online);
        });
    }

    internal void ReportWorkspaceNotice()
    {
        var result = shell.ViewModel.Notice;
        var severity = result.Outcome switch
        {
            ClientOutcome.Success or ClientOutcome.Committed => InfoBarSeverity.Success,
            ClientOutcome.CommittedWithWarning or ClientOutcome.ReadOnly or ClientOutcome.Conflict or
                ClientOutcome.CandidateStale => InfoBarSeverity.Warning,
            ClientOutcome.ValidationFailure or ClientOutcome.IoFailure or ClientOutcome.LoadFailure =>
                InfoBarSeverity.Error,
            _ => InfoBarSeverity.Informational
        };
        Post(new("书架", result.Message, severity,
            RequiresAction: result.Outcome is ClientOutcome.Conflict or ClientOutcome.CandidateStale));
    }

    internal void RefreshLibraryAccessStatus() => SetNotice("library-readonly", shell.ViewModel.IsReadOnly
        ? new("当前书架为只读", shell.ViewModel.CapabilityMessage, InfoBarSeverity.Warning, RequiresAction: true) : null);

    internal void RefreshCatalogStatus(OnlineViewModel online) => SetNotice("catalog", online.CatalogReminder is { } reminder
        ? new(reminder.Title, reminder.Message, InfoBarSeverity.Informational,
            new("前往设置", () => OpenSettingsAsync(page => page.RevealSources()), "CatalogAccessSettings"), RequiresAction: true) : null);

    private async Task OpenSettingsAsync(Action<SettingsPage> reveal)
    {
        await shell.Navigate(WorkspacePage.Settings);
        if (shell.ViewModel.Page == WorkspacePage.Settings) reveal(shell.SettingsView);
    }

    private void OnNextMoeStatus(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != nameof(NextMoeSettingsViewModel.Error))
            return;
        SetNextMoeStatusNotice(shell.Settings.NextMoe.Error,
            shell.Settings.NextMoe.HasPending && shell.Settings.NextMoe.Status is
            {
                Mode: NextMoeAccessMode.Account,
                NeedsLogin: false
            });
    }

    internal void SetNextMoeStatusNotice(string? error, bool recoveryRequired)
    {
        SetNotice("nextmoe-sync", recoveryRequired
            ? new("NextMoe 同步", error ?? "有同步任务需要核对结果。", InfoBarSeverity.Warning,
                new("恢复检查", shell.Settings.NextMoe.RecoverPendingAsync, "NextMoeSyncRecovery"), RequiresAction: true)
            : error is not null ? new("NextMoe", error, InfoBarSeverity.Error,
                shell.Settings.NextMoe.AssociationIssues.Any(issue => issue.EntryId is not null)
                    ? new("查看未完成作品", shell.Collections.OpenNextMoeSyncIssues, "NextMoeAssociationIssues")
                    : null, Dismissible: true) : null);
    }

    private void OnBangumiStatus(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(BangumiSettingsViewModel.NeedsReauthorization)) return;
        SetNotice("bangumi", shell.Settings.Bangumi.NeedsReauthorization
            ? new("番组计划", shell.Settings.Bangumi.Status, InfoBarSeverity.Warning,
                new("前往账号设置", () => OpenSettingsAsync(page => page.RevealBangumi()), "StatusOpenBangumi"), RequiresAction: true)
            : null);
    }

    internal void RefreshSessionStatus(string? audioError)
    {
        var sessionError = shell.Sessions.Error;
        var session = shell.Sessions.Session;
        SetNotice("session-recording-minimum", sessionError is null && session is
        { Timing: SessionTiming.Running, Session.Native.AwaitingRecordingMinimum: true }
            ? new(UiText.Get("游玩计时"), UiText.Get("本次已在计时，累计满 5 分钟后计入游玩历史。")) : null);
        SetNotice("session-persistence", sessionError is null ? null
            : new(UiText.Get("游玩计时"), sessionError, InfoBarSeverity.Error,
                shell.Sessions.CanMutate && session is { Timing: SessionTiming.PersistenceBlocked, Session: not null }
                    ? new(UiText.Get("重试保存"), shell.Sessions.CheckpointAsync, "RetrySessionSave") : null));
        if (audioError != lastAudioError)
        {
            lastAudioError = audioError;
            if (audioError is not null) Post(new("后台静音", audioError, InfoBarSeverity.Error));
        }
    }

    internal void RefreshRecognitionStatus(RecognitionViewModel recognition)
    {
        SetNotice("recognition-storage", recognition.PersistenceError is { } error
            ? new("识别记录", error, InfoBarSeverity.Error) : null);

        var progress = recognition.Progress;
        if (recognition.HasRecognitionWork)
        {
            double? percent = progress.Total > 0 ? 100d * progress.Processed / progress.Total : null;
            SetTask("recognition", "作品识别", recognition.ProgressText, percent,
                new("取消识别", recognition.CancelAll, "CancelStatusRecognition"));
        }
        else if (HasTask("recognition"))
        {
            ClearTask("recognition");
            if (shell.Stopping || shell.CommandsBlocked || progress.Total == 0) return;
            bool requiresAction = progress.NeedsReview > 0 || progress.Stale > 0;
            var severity = progress.Failed > 0 ? InfoBarSeverity.Error
                : requiresAction ? InfoBarSeverity.Warning
                : progress.Cancelled > 0 ? InfoBarSeverity.Informational : InfoBarSeverity.Success;
            Post(new("作品识别", recognition.ProgressText, severity, recognition.Reviews.Length > 0
                ? new("查看待核对", shell.OpenPendingReviewAsync, "StatusPendingReview") : null, RequiresAction: requiresAction));
        }
    }

    private void OnFilesStatus(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FilesViewModel.ScanMessage) || sender is not FilesViewModel files) return;
        if (files.IsScanning)
            SetTask("import-scan", "扫描游戏文件夹", files.ScanMessage,
                cancel: new("取消扫描", files.CancelScan, "CancelStatusScan"));
        else if (HasTask("import-scan"))
        {
            ClearTask("import-scan");
            if (files.Stage == ImportStage.Failed)
                Post(new("扫描游戏文件夹", files.ScanMessage, InfoBarSeverity.Error));
        }
    }

    private void OnStatisticsStatus(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(StatisticsViewModel.Error) || sender is not StatisticsViewModel stats) return;
        var error = stats.Error;
        if (error == lastStatisticsError) return;
        lastStatisticsError = error;
        if (error is not null) Post(new("游玩统计", error, InfoBarSeverity.Error));
    }

    private void OnAppUpdateState(object? sender, PropertyChangedEventArgs e)
    {
        if (shell.Stopping) return;
        var updates = shell.Settings.Updates;
        SetNotice("app-update", updates.Latest is { } release
            ? new("更新与反馈", updates.IsChannelChange ? $"可切换至 {release.Version}。" : $"版本 {release.Version} 可用。",
                InfoBarSeverity.Informational, new("查看更新", () => OpenSettingsAsync(page => page.RevealUpdates()), "StatusOpenUpdates"))
            : null);
        if (updates.IsBusy)
            SetTask("app-update", "程序更新", updates.Message, updates.Downloading
                ? updates.Progress
                : null,
                updates.CanCancel ? new("取消更新", updates.Cancel, "CancelStatusUpdate") : null);
        else
            ClearTask("app-update");
    }

}
