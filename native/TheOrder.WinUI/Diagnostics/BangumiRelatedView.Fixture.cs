using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class BangumiRelatedView
{
    internal async Task FixtureAsync(string action, BangumiRelationKind? kind, string? id)
    {
        switch (action)
        {
            case "expand":
                RefreshContext?.Invoke();
                await model.ExpandAsync();
                break;
            case "collapse":
                model.Collapse();
                break;
            case "refresh":
                RefreshContext?.Invoke();
                await model.RefreshAsync();
                break;
            case "cancel":
                model.Cancel();
                break;
            case "select" when kind is { } value:
                Show(RelatedWorksPage.List(value));
                break;
            case "all":
                Show(RelatedWorksPage.List());
                break;
            case "open" or "openCatalog" when id is not null:
                var media = action == "open";
                var item = model.Rows.FirstOrDefault(x => (media ? x.Bangumi?.Id : x.Catalog?.Id) == id)
                    ?? throw new InvalidDataException(media
                        ? "Related subject absent."
                        : "Related catalog work absent.");
                navigationFocusKey = item.Key;
                if ((media ? openMedia : openCatalog) is { } navigate) await navigate(item);
                break;
            case "sources":
                sources.IsExpanded = true;
                sources.StartBringIntoView();
                break;
            case "rawEvidence":
                sources.IsExpanded = true;
                rawSources.IsExpanded = true;
                rawSources.StartBringIntoView();
                break;
            case "show":
                StartBringIntoView();
                break;
        }
    }

    internal object Evidence => new
    {
        state = model.State.ToString(),
        expanded = model.IsExpanded,
        status = status.Text,
        subjectId = model.Identity?.SubjectId,
        selectedKind = page.Kind?.ToString() ?? "All",
        total = model.Rows.Length,
        bangumiTotal = model.Items.Length,
        catalogTotal = model.CatalogRows.Length,
        fromCache = model.Result?.FromCache,
        stale = model.Result?.IsStale,
        warning = model.Result?.Warning,
        complete = page.Complete,
        semanticWarning = model.SemanticWarning,
        semanticBusy = model.SemanticBusy,
        semanticEvidence = model.SemanticEvidence,
        gameIdentityBusy = model.GameIdentityBusy,
        gameIdentityWarning = model.GameIdentityWarning,
        gameIdentities = model.GameIdentities,
        mergedGames = model.Rows.Count(row => row.LinkedBangumiSubjectId is not null),
        filterCorners = choices.Values.Prepend(all).Prepend(overview).Select(button => new
        {
            corner = button.CornerRadius.TopLeft,
            style = ReferenceEquals(button.Style, Microsoft.UI.Xaml.Application.Current.Resources["SegmentItem"])
                ? "SegmentItem" : "Unknown",
            active = button.IsChecked,
            visible = button.Visibility == Visibility.Visible
        }).ToArray(),
        kinds = Kinds.Select(kind => new
        {
            kind = kind.ToString(),
            count = model.Rows.Count(x => x.Kind == kind)
        }).ToArray(),
        visibleCards = displayed.Count,
        canReload = reload.IsEnabled,
        canCancel = model.CanCancel,
        width = ActualWidth,
        sourcesExpanded = sources.IsExpanded,
        rawEvidenceExpanded = rawSources.IsExpanded,
        sourceSummary = sourceBody.Children.OfType<TextBlock>().Where(line => line.Visibility == Visibility.Visible)
            .Select(line => line.Text).ToArray(),
        focusedCard = FocusedKey,
        displayed = displayed.Select(x => new
        {
            x.Item.Id,
            x.Item.Title,
            x.Item.Label,
            x.Item.Provider,
            x.Item.RawRelation,
            x.Item.Evidence,
            x.Item.Url,
            x.Item.GroupName,
            x.Item.Priority,
            x.Item.LinkedBangumiSubjectId
        }).ToArray(),
        cardSizes = displayed.Select(x => new
        {
            width = x.ActualWidth,
            height = x.ActualHeight
        }).ToArray(),
        images = displayed.Select(x => new { x.Picture.SourceStatus, x.Picture.HasImage }).ToArray()
    };
}
