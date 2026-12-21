namespace TheOrder.Presentation;

public abstract class AuthorizationSettingsViewModel : ObservableState
{
    private readonly ViewCommand command = new();
    private bool stopped;

    public bool Busy => command.Busy;
    public bool CanOperate => !stopped && !Busy;
    public string Message { get; private set; } = "";

    public abstract void RefreshState();

    protected abstract string? FailureMessage(Exception error);

    protected Task<bool> Run(Func<CancellationToken, Task> action, string success, string progress)
    {
        if (!CanOperate) return Task.FromResult(false);
        Message = progress;
        return command.SubmitAsync(async token =>
        {
            RefreshState();
            try
            {
                await action(token);
                if (stopped) return false;
                Message = success;
                return true;
            }
            catch (OperationCanceledException)
            {
                if (!stopped) Message = "已取消操作。";
            }
            catch (Exception error) when (FailureMessage(error) is { } failure)
            {
                if (!stopped) Message = failure;
            }
            return false;
        }, () =>
        {
            if (!stopped) RefreshState();
        });
    }

    public void Cancel() => command.Cancel();

    public Task DrainAsync()
    {
        var work = command.Pending;
        Cancel();
        return work;
    }

    protected void StopCommands()
    {
        stopped = true;
        Cancel();
    }
}
