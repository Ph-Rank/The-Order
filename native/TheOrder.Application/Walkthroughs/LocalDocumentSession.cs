namespace TheOrder.Application;

// One open document per reader. Hold the lease from the selection check
// through rendering so that a file switch or close cannot dispose a PDF
// while another page request is still using its backing stream.
public sealed class LocalDocumentSession(ILocalReadingLibrary? library)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private (string Path, ILocalReadingDocument Document)? current;

    public int PageCount => current?.Document.PageCount ?? 0;

    public ValueTask<SemaphoreLease> EnterAsync(CancellationToken cancellation = default) =>
        SemaphoreLease.EnterAsync(gate, cancellation);

    public async ValueTask<ILocalReadingDocument> OpenAsync(LocalReadingFile file, CancellationToken cancellation)
    {
        if (library is null) throw new InvalidOperationException("本地阅读器未配置。");
        if (current is { } opened && opened.Path == file.Path) return opened.Document;

        ReleaseDocument();
        var document = await library.OpenAsync(file, cancellation);
        current = (file.Path, document);
        return document;
    }

    public async Task CloseAsync()
    {
        using var lease = await EnterAsync().ConfigureAwait(false);
        ReleaseDocument();
    }

    private void ReleaseDocument()
    {
        var previous = current;
        current = null;
        previous?.Document.Dispose();
    }
}
