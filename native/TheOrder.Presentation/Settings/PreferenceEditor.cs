namespace TheOrder.Presentation;

// One UI-owned read and at most one write. Closing joins an admitted save, even
// when a PropertyChanged listener requests shutdown before SaveAsync starts.
public abstract class PreferenceEditor<T>(IPreferenceStore<T> store, string message = "", bool enabled = true)
    : ObservableState, IAsyncDisposable
{
    private readonly ViewOperations lifetime = new();
    private Task? load;
    private bool writable;

    protected IPreferenceStore<T> Store => store;
    public bool CanChange => enabled && writable && !lifetime.Stopped;
    public string Message { get; protected set; } = message;

    public Task InitializeAsync() => load ?? ViewCommand.Track(ref load!, ReadAsync);

    private Task ReadAsync() => lifetime.Run(async () =>
    {
        try
        {
            var read = await store.LoadAsync();
            if (lifetime.Stopped) return;
            Loaded(read);
            writable = !read.ReadOnly;
        }
        catch (Exception)
        {
            if (!lifetime.Stopped) Unavailable();
        }
        if (!lifetime.Stopped) NotifyAll();
    });

    protected Task WriteAsync(T value, Action? applyPreview = null) => lifetime.Run(async () =>
    {
        if (!CanChange) return;
        writable = false;
        try
        {
            applyPreview?.Invoke();
            NotifyAll();
            await SaveAsync(value);
        }
        finally
        {
            writable = true;
            if (!lifetime.Stopped) NotifyAll();
        }
    });

    protected abstract void Loaded(PreferenceRead<T> read);

    protected abstract void Unavailable();

    protected abstract Task SaveAsync(T value);

    public ValueTask DisposeAsync() => lifetime.DisposeAsync();
}
