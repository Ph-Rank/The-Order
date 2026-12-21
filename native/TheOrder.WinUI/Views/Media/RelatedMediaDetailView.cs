using Microsoft.UI.Xaml.Automation;

namespace TheOrder.WinUI.Views;

public sealed record RelatedMediaReaders(
    IBangumiSubjectDetailsReader Subjects, IMusicBrainzReader Music, IMusicBrainzEntityReader MusicEntities,
    AniListService AniList, BangumiWatchDataService WatchLinks, IBangumiEpisodesReader Episodes,
    IBookBibliographyReader Books, IBangumiBookRelationsReader BookRelations);

// The active page owns its requests and navigation. Reuse the (at most
// three) subtrees, but never construct a second reader just to show one.
public sealed class RelatedMediaDetailView : Grid, IDisposable
{
    private readonly RelatedMediaReaders readers;
    private readonly IImagePipeline images;
    private readonly Func<string, Task> open;
    private bool disposed;

    internal RelatedMediaPage? Current { get; private set; }

    internal RelatedMediaDetailView(RelatedMediaReaders readers, IImagePipeline images,
        Func<string, Task> open)
    {
        this.readers = readers;
        this.images = images;
        this.open = open;
        AutomationProperties.SetAutomationId(this, "RelatedMediaDetail");
    }

    public Task OpenAsync(BangumiRelationItem item, string originTitle, string? label, string? evidence,
        CancellationToken cancellation = default)
    {
        if (disposed) return Task.CompletedTask;
        if (Current is not null)
        {
            Current.Deactivate();
            Current.Visibility = Visibility.Collapsed;
        }
        Current = item.Kind switch
        {
            BangumiRelationKind.Anime or BangumiRelationKind.Book =>
                Children.OfType<AniListDetailView>().FirstOrDefault() ?? new AniListDetailView(readers, images, open),
            BangumiRelationKind.Music =>
                Children.OfType<MusicBrainzAlbumView>().FirstOrDefault() ??
                    new MusicBrainzAlbumView(readers.Subjects, readers.Music, images, open, readers.MusicEntities),
            _ => Children.OfType<BangumiGameView>().FirstOrDefault() ??
                new BangumiGameView(readers.Subjects, images, open)
        };
        if (!Children.Contains(Current)) Children.Add(Current);
        Current.Visibility = Visibility.Visible;
        return Current.OpenAsync(item, originTitle, label, evidence, cancellation);
    }

    internal object? Evidence => Current?.Report;

    internal bool GoBackMedia() => Current?.GoBack() == true;
    public void Deactivate() => Current?.Deactivate();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var page in Children.OfType<RelatedMediaPage>()) page.Dispose();
    }
}

public abstract class RelatedMediaPage : Grid, IDisposable
{
    private bool disposed;

    protected bool Active { get; private set; }
    protected string OriginTitle { get; private set; } = "";
    protected string? RelationLabel { get; private set; }
    protected string? RelationEvidence { get; private set; }

    private protected RelatedMediaPage()
    {
        // Ignore a deferred unload after the view has already been reattached.
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Deactivate();
        };
    }

    internal Task OpenAsync(BangumiRelationItem item, string originTitle, string? label, string? evidence,
        CancellationToken cancellation)
    {
        if (disposed) return Task.CompletedTask;
        Active = true;
        OriginTitle = originTitle;
        RelationLabel = label;
        RelationEvidence = evidence;
        return OpenCoreAsync(item, cancellation);
    }

    private protected ExternalLinkButton SourceLink(string label, string url, Func<string, Task> open,
        TextBlock status, string failure)
    {
        var link = new ExternalLinkButton { Content = label };
        link.Click += async (_, _) =>
        {
            try
            {
                await open(url);
            }
            catch
            {
                if (!Active) return;
                status.Text = failure;
                status.Visibility = Visibility.Visible;
            }
        };
        return link;
    }

    private protected ContentDialog? AssociationDialog { get; private set; }

    private protected async Task<bool> ConfirmAssociationAsync(ContentDialog dialog)
    {
        if (!Active || AssociationDialog is not null) return false;
        AssociationDialog = dialog;
        try
        {
            return await dialog.ShowInShellAsync() == ContentDialogResult.Primary && AssociationDialog == dialog;
        }
        finally
        {
            if (AssociationDialog == dialog) AssociationDialog = null;
        }
    }

    protected abstract Task OpenCoreAsync(BangumiRelationItem item, CancellationToken cancellation);

    internal abstract Task RefreshAsync();

    internal abstract void Cancel();

    internal virtual bool GoBack() => false;

    internal abstract object Report { get; }

    protected abstract void OnLeave();

    protected abstract void Release();

    public void Deactivate()
    {
        if (!Active) return;
        Active = false;
        var dialog = AssociationDialog;
        AssociationDialog = null;
        dialog?.Hide();
        OnLeave();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Deactivate();
        Release();
    }
}
