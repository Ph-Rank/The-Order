namespace TheOrder.Presentation;

public abstract class AuthorizationSettingsViewModel : ObservableState
{
    private CancellationTokenSource? operation;
    private Task pending = Task.CompletedTask;
    private bool stopped;

    public bool Busy => operation is not null;
    public bool CanOperate => !stopped && !Busy;
    public string Message { get; private set; } = "";

    public abstract void RefreshState();
    protected abstract string? FailureMessage(Exception error);

    protected Task Run(Func<CancellationToken, Task> action, string success, string progress)
    {
        if (!CanOperate) return Task.CompletedTask;
        // A synchronous PropertyChanged subscriber may call DrainAsync or start
        // another operation on completion. Publish this operation before notifying.
        var started = new TaskCompletionSource<Task>();
        var tracked = pending = started.Task.Unwrap();
        started.SetResult(RunAsync(action, success, progress));
        return tracked;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, string success, string progress)
    {
        using var request = new CancellationTokenSource();
        operation = request;
        Message = progress;
        try
        {
            RefreshState();
            try { await action(request.Token); if (!stopped) Message = success; }
            catch (OperationCanceledException) { if (!stopped) Message = "已取消操作。"; }
            catch (Exception error) when (FailureMessage(error) is { } failure) { if (!stopped) Message = failure; }
        }
        finally { operation = null; if (!stopped) RefreshState(); }
    }

    public void Cancel() => operation?.Cancel();
    public async Task DrainAsync() { var work = pending; Cancel(); await work; }
    protected void StopCommands() { stopped = true; Cancel(); }
}
