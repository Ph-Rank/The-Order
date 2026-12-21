using TheOrder.Domain;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

// Details and Discover use the same bounded Test commands. Each view drives
// its own controls, so none of these fields need to become public UI APIs.
public sealed partial class DetailsPage
{
    internal bool HasExclusiveContentBody => (DetailsRoot.Visibility == Visibility.Visible) != Browsing
        && (!Browsing || ReferenceEquals(RelatedMediaHost.Content, browser) && browser.HasExclusiveContentBody);

    internal object BangumiEvidence => new
    {
        exclusiveContentBody = HasExclusiveContentBody,
        relations = BangumiRelated.Evidence,
        mediaVisible = browser.RootMedia is not null,
        media = browser.RootMedia?.Evidence,
        catalogVisible = Browsing && browser.Current is not null,
        catalog = browser.RelationEvidence,
        gameId = ViewModel.Draft?.Source.Id,
        gameScroll = DetailsScroll.VerticalOffset,
        catalogFade = browser.PageFade,
        detailFade = InteractionMotion.PageEvidence(DetailsRoot),
        contentLanguage = RichCatalog.LanguageEvidence,
        releases = RichCatalog.ReleaseEvidence
    };

    internal async Task BangumiFixtureAsync(string action, BangumiRelationKind? kind = null, string? subjectId = null)
    {
        if (action == "catalogEntityOpen")
        {
            var parts = subjectId?.Split(':');
            if (!Program.IsTest || parts is not { Length: 2 }
                || !Enum.TryParse<CatalogEntityKind>(parts[0], out var entityKind)
                || entityKind is not (CatalogEntityKind.Character or CatalogEntityKind.CreditName or
                    CatalogEntityKind.Person or CatalogEntityKind.Company)
                || !CatalogIds.IsNextMoe(parts[1]))
                throw new InvalidDataException("Isolated typed entity fixture required.");
            await OpenCatalogAsync(new(entityKind, parts[1], "公开目录实体只读验证"));
            return;
        }
        if (Browsing && browser.Current is not null && action != "back")
        {
            await browser.RelatedFixtureAsync(action, kind, subjectId);
            return;
        }
        switch (action)
        {
            case "catalogOpen" when subjectId is not null:
                if (!Program.IsTest || !CatalogIds.IsNextMoe(subjectId))
                    throw new InvalidDataException("Isolated catalog fixture required.");
                await OpenCatalogAsync(new(CatalogEntityKind.Work, subjectId, "公开目录只读验证"));
                break;
            case "releaseRebind":
                if (!Program.IsTest) throw new InvalidOperationException("Test profile required.");
                var metadata = ViewModel.Draft?.Source.Metadata;
                if (metadata is not null)
                {
                    RichCatalog.SetWork(metadata);
                    RichCatalog.SetWork(metadata);
                    await RichCatalog.ReleasesFixtureAsync("releaseExpand");
                }
                break;
            case "aniOpen" or "mediaOpen" when subjectId is not null:
                if (!Program.IsTest
                    || !CatalogIds.IsNumber(subjectId)
                    || kind is not (null or BangumiRelationKind.Anime or BangumiRelationKind.Book or
                        BangumiRelationKind.Music))
                    throw new InvalidDataException("Isolated public subject fixture required.");
                EnterBrowser();
                await browser.OpenMediaAsync(new(subjectId, kind ?? BangumiRelationKind.Anime,
                    kind == BangumiRelationKind.Book
                    ? "书籍"
                    : "动画", "", "隔离验证", null), "隔离只读验证",
                    "隔离只读验证",
                    "Test fixture directly opens a public Bangumi identity; no synthetic relation is asserted as real.");
                break;
            case "back":
                await GoBackCatalogAsync();
                break;
            default:
                await CatalogBrowserView.DispatchFixtureAsync(RichCatalog, BangumiRelated, browser.RootMedia,
                    action, kind, subjectId);
                break;
        }
    }
}

public sealed partial class CatalogBrowserView
{
    internal object RelationEvidence => new
    {
        currentId = current?.Id,
        currentKind = current?.Kind.ToString(),
        incoming = incoming?.Label,
        origin = incoming?.OriginId,
        originTitle = incoming?.OriginTitle,
        rawRelation = incoming?.RawRelation,
        relationEvidence = incoming?.Evidence,
        sourceUrl = IncomingSourceUrl(incoming?.SourceUrl),
        historyDepth = history.Count,
        scroll = scroll.VerticalOffset,
        relations = relatedWorks?.Evidence,
        mediaVisible = current is not null && MediaActive,
        media = current is null ? null : mediaDetail.Evidence,
        releases = workContent?.ReleaseEvidence,
        entityFacts = current?.Kind is not (null or CatalogEntityKind.Work)
            ? body.Children.OfType<TextBlock>()
                .Concat(VisualTree.Descendants(body).OfType<TextBlock>().Where(x => Equals(x.Tag, "entity-facts")))
                .Select(x => x.Text).ToArray()
            : null,
        entitySources = body.Children.OfType<Expander>().Where(x => Equals(x.Tag, "entity-sources"))
            .SelectMany(x => x.Content is StackPanel panel ? panel.Children.OfType<TagFlowPanel>() : [])
            .SelectMany(x => x.Children.OfType<HyperlinkButton>()).Select(x => new
            {
                label = x.Content?.ToString(),
                url = x.Tag as string
            }).ToArray(),
        focus = XamlRoot is not null && Microsoft.UI.Xaml.Input.FocusManager
            .GetFocusedElement(XamlRoot) is DependencyObject focused
            ? Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(focused) : null
    };

    internal Task RelatedFixtureAsync(string action, BangumiRelationKind? kind, string? id)
    {
        if (action == "catalogEntitySources")
        {
            if (!Program.IsTest) throw new InvalidOperationException("Test profile required.");
            foreach (var expander in body.Children.OfType<Expander>().Where(x => Equals(x.Tag, "entity-sources")))
                expander.IsExpanded = true;
            return Task.CompletedTask;
        }
        // Saved-link edits are only driven on the originating details page.
        if (action is "aniUserLinks" or "aniOpenSaved" or "aniRemoveSaved" or "aniDecisionConfirm" or
            "aniDecisionCancel")
            return Task.CompletedTask;
        return DispatchFixtureAsync(workContent, relatedWorks, MediaActive ? mediaDetail : null, action, kind, id);
    }

    // The same Test-profile commands drive both hosts. Keep each concrete
    // action with the control that owns the corresponding interaction.
    internal static Task DispatchFixtureAsync(CatalogContentView? content, BangumiRelatedView? related,
        RelatedMediaDetailView? media,
        string action, BangumiRelationKind? kind, string? id)
    {
        if (action is "releaseExpand" or "releaseRefresh" or "releaseInspect" or "releaseFilter" or "releaseRow"
            or "releaseCollapse" or "releaseCancel" or "releaseNext")
            return content?.ReleasesFixtureAsync(action, id) ?? Task.CompletedTask;
        if (action == "mediaCancel")
        {
            media?.Current?.Cancel();
            return Task.CompletedTask;
        }
        if (action == "mediaRefresh") return media?.Current?.RefreshAsync() ?? Task.CompletedTask;
        if (media?.Current is { } page)
        {
            if (action.StartsWith("music", StringComparison.Ordinal))
                return page is MusicBrainzAlbumView music ? music.FixtureAsync(action, id) : Task.CompletedTask;
            if (action.StartsWith("ani", StringComparison.Ordinal) ||
                action.StartsWith("book", StringComparison.Ordinal)
                || action.StartsWith("watch", StringComparison.Ordinal))
                return page is AniListDetailView ani ? ani.FixtureAsync(action, id) : Task.CompletedTask;
        }
        return related?.FixtureAsync(action, kind, id) ?? Task.CompletedTask;
    }
}

public sealed partial class CatalogContentView
{
    internal object ImageEvidence => artwork.Select(a => new
    {
        a.Kind,
        a.View.SourceStatus,
        a.View.HasImage,
        width = a.View.ActualWidth,
        height = a.View.ActualHeight
    }).ToArray();

    internal object LanguageEvidence => languageInfo is null ? Array.Empty<object>() : new[] { languageInfo.Evidence };
    internal object ReleaseEvidence => releases.Evidence;

    internal async Task ReleasesFixtureAsync(string action, string? value = null)
    {
        if (action is not ("releaseInspect" or "releaseCollapse" or "releaseCancel"))
            moreInformation.IsExpanded = true;
        var model = releases.Model;
        switch (action)
        {
            case "releaseExpand":
                var id = model.WorkId;
                await model.ExpandAsync();
                if (model.WorkId == id && id is not null && IsLoaded)
                    releases.StartBringIntoView(new BringIntoViewOptions
                    {
                        VerticalAlignmentRatio = 0,
                        AnimationDesired = false
                    });
                break;
            case "releaseCollapse":
                model.Collapse();
                break;
            case "releaseCancel":
                model.Cancel();
                break;
            case "releaseNext":
                await model.NextAsync();
                break;
            case "releaseRefresh":
                await model.RefreshAsync();
                break;
            case "releaseFilter":
                var filters = (value ?? "").Split('|');
                model.SetFilters(filters.ElementAtOrDefault(0), filters.ElementAtOrDefault(1),
                    filters.ElementAtOrDefault(2));
                break;
            case "releaseRow" when value is not null:
                releases.ExpandRowForFixture(value);
                break;
            case "releaseInspect": break;
            default: throw new ArgumentException("Unknown releases fixture action.", nameof(action));
        }
    }
}
