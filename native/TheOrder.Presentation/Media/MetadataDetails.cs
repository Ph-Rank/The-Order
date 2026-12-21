namespace TheOrder.Presentation;

public enum MetadataState { Idle, Loading, Ready, Cancelled, Failed }

// A read-only detail has one identity and the last accepted result for that identity.
// A refresh may keep it only on cancellation or a transient failure of its own reader.
public abstract class MetadataDetails<TItem, TResult, TError>(string loading, string failure) : ObservableState,
    IDisposable
    where TItem : class where TResult : class where TError : MetadataException
{
    private readonly PageRequest request = new();

    public TItem? Item { get; private set; }
    public TResult? Result { get; private set; }
    public MetadataState State { get; private set; }
    public string Message { get; private set; } = "";
    public long Version => request.Version;
    public bool IsBusy => request.Pending;
    public bool CanLoad => request.Idle && Item is not null && State != MetadataState.Idle;
    public bool CanCancel => IsBusy;

    protected abstract string Cancelled { get; }

    protected virtual string FailureMessage(string message) => message;

    protected abstract Task<(TResult Value,
        string? Warning)> ReadAsync(TItem item, bool refresh, CancellationToken token);

    protected Task OpenAsync(TItem? item, string invalid, CancellationToken cancellation)
    {
        if (!request.Cancel()) return Task.CompletedTask;
        Item = item;
        Result = null;
        if (item is not null) return LoadAsync(item, false, cancellation);
        Publish(MetadataState.Failed, invalid);
        return Task.CompletedTask;
    }

    protected void Restore(TItem? item, TResult? value, string message)
    {
        if (!request.Cancel()) return;
        Item = item;
        Result = value;
        Publish(item is null ? MetadataState.Failed : MetadataState.Ready, message);
    }

    private void Publish(MetadataState state, string message)
    {
        State = state;
        Message = message;
        NotifyAll();
    }

    public Task RefreshAsync(CancellationToken cancellation = default) =>
        CanLoad ? LoadAsync(Item!, true, cancellation) : Task.CompletedTask;

    private Task LoadAsync(TItem item, bool refresh, CancellationToken cancellation)
    {
        (TResult Value, string? Warning) response = default;
        return request.RunAsync(async token =>
        {
            Publish(MetadataState.Loading, loading);
            token.ThrowIfCancellationRequested();
            response = await ReadAsync(item, refresh, token);
        }, error =>
        {
            if (error is OperationCanceledException)
                Publish(MetadataState.Cancelled, Cancelled);
            else if (error is not null)
            {
                if (error is not TError { Transient: true }) Result = null;
                Publish(MetadataState.Failed, FailureMessage(error is TError ? error.Message : failure));
            }
            else
            {
                Result = response.Value;
                Publish(MetadataState.Ready, response.Warning ?? "");
            }
        }, cancellation);
    }

    public void Cancel()
    {
        if (CanCancel && request.Cancel()) Publish(MetadataState.Cancelled, Cancelled);
    }

    public void Deactivate()
    {
        if (request.Cancel()) Publish(MetadataState.Idle, "");
    }

    public void Dispose()
    {
        if (!request.Cancel(close: true)) return;
        Item = null;
        Result = null;
    }
}
