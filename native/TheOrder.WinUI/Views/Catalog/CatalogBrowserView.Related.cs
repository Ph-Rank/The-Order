using TheOrder.Domain;

namespace TheOrder.WinUI.Views;

public sealed partial class CatalogBrowserView
{
    private BangumiRelatedView? relatedWorks;
    private readonly RelatedMediaDetailView mediaDetail;

    private bool MediaActive => mediaDetail.Visibility == Visibility.Visible;
    internal RelatedMediaDetailView? RootMedia => MediaActive && current is null ? mediaDetail : null;

    internal bool HasExclusiveContentBody => MediaActive != (catalogPage.Visibility == Visibility.Visible)
        && (MediaActive ? mediaDetail.Current is { Visibility: Visibility.Visible } : current is not null);

    private BangumiRelationIdentity? relatedIdentity;
    private string browseLifetime = "";
    private double mediaReturnOffset;

    private void ShowRelated()
    {
        var request = selection.Token;
        browseLifetime = Guid.NewGuid().ToString("N");
        var view = views.Related(OpenBangumiSourceAsync,
            identity => selection.Accepts(request)
                && !MediaActive && current?.Kind == CatalogEntityKind.Work && current.Id == selection.Entry?.Work.Id &&
                relatedIdentity == identity,
            OpenMediaAsync, card => card.Catalog is not { } entity || !selection.Accepts(request) ||
                selection.Entry?.Work is not { } origin ? Task.CompletedTask
                : OpenAsync(entity, incoming: new(origin.Id, origin.Title, card.Label, card.RawRelation,
                    card.Evidence, card.Url)));
        relatedWorks = view;
        view.PresentationChanged = position.Resume;
        body.Children.Add(view);
        UpdateRelated();
    }

    private void UpdateRelated()
    {
        if (relatedWorks is null || MediaActive || selection.Entry?.Work is not { } work) return;
        BangumiRelationIdentityResolver.TryCreateCatalog(work, browseLifetime, out relatedIdentity, out var reason);
        if (relatedIdentity is not null)
            relatedIdentity = relatedIdentity with { AccessScope = views.BangumiScope };
        relatedWorks.SetCatalog(work);
        relatedWorks.SetContext(relatedIdentity, reason);
    }

    private Task OpenMediaAsync(RelatedWorkCard card) =>
        card.Bangumi is { } item && selection.Entry?.Work is { } work
            ? OpenMediaAsync(item, work.Title, card.Label, card.Evidence, selection.Token)
            : Task.CompletedTask;

    // A library link can open directly into the same media tree, without a catalog parent.
    internal Task OpenMediaAsync(BangumiRelationItem item, string origin, string label, string evidence,
        CancellationToken token = default)
    {
        position.Cancel();
        mediaReturnOffset = scroll.VerticalOffset;
        relatedWorks?.CancelPending();
        hero?.ReleaseBeforeLeave();
        SuspendGameVideos();
        catalogPage.Visibility = Visibility.Collapsed;
        InteractionMotion.StopPage(catalogPage);
        InteractionMotion.EnterPage(mediaDetail, PageMotion.Forward);
        return mediaDetail.OpenAsync(item, origin, label, evidence, token);
    }

    private void HideMedia()
    {
        mediaDetail.Deactivate();
        mediaDetail.Visibility = Visibility.Collapsed;
        InteractionMotion.StopPage(mediaDetail);
        catalogPage.Visibility = Visibility.Visible;
    }

    private void CloseMedia()
    {
        if (!MediaActive) return;
        HideMedia();
        if (selection.Entry is not null) title.Visibility = Visibility.Collapsed;
        relatedWorks?.ResumeNavigation();
        if (current is not null) position.Restore(mediaReturnOffset);
        if (selection.Entry is { } cached) hero?.SetPresentation(cached);
        InteractionMotion.EnterPage(catalogPage, PageMotion.Back);
    }

    private void StopRelated()
    {
        HideMedia();
        relatedWorks?.Dispose();
        relatedWorks = null;
        relatedIdentity = null;
    }

    public void InvalidateBangumiAccess()
    {
        CloseMedia();
        relatedIdentity = null;
        relatedWorks?.SetContext(null, "番组计划访问方式已变化，请重新打开作品。");
        if (IsLoaded) UpdateRelated();
    }

    private bool RestoreCatalogFocus()
    {
        if (!selection.Active || catalogLoading || relatedWorks?.IsSettled == false) return false;
        relatedWorks?.RestoreNavigationFocus();
        return true;
    }

    private static Task OpenBangumiSourceAsync(string url) =>
        ExternalLinkButton.OpenBangumiSubjectAsync(url, "未能打开来源网页。");

    internal void DisposeRelated()
    {
        DisposeGameVideos();
        StopRelated();
        mediaDetail.Dispose();
    }
}
