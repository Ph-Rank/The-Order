using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class BookPublicationView
{
    internal async Task FixtureAsync(string action, string? id)
    {
        if (model.Page.Source is null) return;
        switch (action)
        {
            case "bookExpand":
                await model.ExpandAsync();
                break;
            case "bookCollapse":
                model.Collapse();
                break;
            case "bookRelations":
                await model.ExpandAsync();
                syncing = true;
                relations.IsExpanded = true;
                syncing = false;
                await model.LoadRelationsAsync();
                break;
            case "bookOpen" when id is not null && relations.IsExpanded:
                await model.OpenRelatedAsync(id);
                break;
            case "bookSearch":
                await model.ExpandAsync();
                ndl.IsExpanded = true;
                await SearchAsync();
                break;
            case "bookPreview" when id is not null:
                await model.PreviewAsync(id);
                break;
            case "bookConfirm":
                await model.ConfirmAsync();
                break;
            case "bookForget" when id is not null:
                await model.ForgetAsync(id);
                break;
            case "bookReload":
                await model.ReloadBindingsAsync();
                break;
            case "bookNext":
                await model.NextAsync();
                break;
            case "bookBack":
                GoBack();
                break;
            case "bookCancel":
                model.Cancel();
                break;
            case "bookInspect" when id is "relations":
                Bring(relations);
                return;
            case "bookInspect" when id is "candidates":
                Bring(candidateCards);
                return;
            case "bookInspect" when id is "preview":
                Bring(previewBody);
                return;
            case "bookInspect" when id is "saved":
                Bring(savedBody);
                return;
            case "bookInspect" when id is "search":
                ndl.IsExpanded = true;
                Bring(ndl);
                return;
        }
        if (action is "bookPreview" or "bookConfirm")
            Bring(previewBody);
        else if (action == "bookRelations")
            Bring(relations);
        else if (action == "bookSearch")
            Bring(candidateCards);
        else Bring(section);
    }

    internal object Evidence => new
    {
        source = model.Page.Source?.Identity,
        title = model.Page.Source?.Title,
        displayedTitle = heading.Text,
        chapterNotice = chapterNotice.Text,
        contentLanguage = ContentLanguage.Current,
        expanded = model.Expanded,
        state = model.State.ToString(),
        busy = model.IsBusy,
        historyDepth = model.HistoryDepth,
        status = model.Message,
        incoming = model.Page.Incoming,
        canConfirm = model.CanConfirm,
        confirmationBlock = model.Page.ConfirmationBlock,
        relationExpanded = relations.IsExpanded,
        relations = model.Page.Relations?.Snapshot.Items.Where(x => x.Kind == BangumiRelationKind.Book)
            .Select(x => new { x.Id, x.Relation }).ToArray(),
        candidates = model.Page.Candidates.Select(x => x.Publication).Select(x => new
        {
            x.Id,
            x.Title,
            x.Isbns,
            x.IsAggregate
        }).ToArray(),
        nextStart = model.Page.Search?.Page.NextStart,
        preview = model.Page.Preview?.Publication,
        previewFromSearch = model.Page.Preview?.FromSearch,
        saved = model.Page.Bindings.Select(x => x.PublicationId).ToArray(),
        bindingsLoaded = model.Page.BindingsLoaded,
        reading = reading.Evidence,
        candidateHitTargets = candidateCards.Children.OfType<Button>().Select(InteractiveCardEvidence.Hit).ToArray(),
        width = ActualWidth
    };
}
