using System.Collections.Immutable;
using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using TheOrder.Domain;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

internal sealed record RelatedWorksBrowseState(RelatedWorksPage Page, string? FocusKey, bool Sources, bool Evidence);

internal readonly record struct RelatedWorksPage(bool Complete, BangumiRelationKind? Kind, int Limit)
{
    private const int PageSize = 24;
    public static RelatedWorksPage Overview => new(false, null, PageSize);
    public static RelatedWorksPage List(BangumiRelationKind? kind = null) => new(true, kind, PageSize);
    public RelatedWorksPage Next() => this with { Limit = Limit + PageSize };
    public RelatedWorksPage Restore() => this with { Limit = Math.Clamp(Limit, PageSize, 768) };

    public IEnumerable<RelatedWorkCard> Cards(ImmutableArray<RelatedWorkCard> rows,
        ILookup<BangumiRelationKind, RelatedWorkCard> byKind)
    {
        if (!Complete) return byKind.SelectMany(group => group.Take(group.Key == BangumiRelationKind.Anime ? 4 : 3));
        return Kind is { } kind ? byKind[kind].Take(Limit) : rows.Take(Limit);
    }
}

public sealed partial class BangumiRelatedView : StackPanel, IDisposable
{
    private readonly Dictionary<BangumiRelationKind, ToggleButton> choices = [];
    private readonly Dictionary<BangumiRelationKind, StackPanel> visibleGroups = [];
    private readonly Dictionary<(BangumiRelationKind Kind, string Group), TagFlowPanel> visibleFlows = [];
    private readonly List<RelatedWorkButton> displayed = [];
    private static readonly BangumiRelationKind[] Kinds = [BangumiRelationKind.Anime, BangumiRelationKind.Music,
        BangumiRelationKind.Book, BangumiRelationKind.Game];
    private readonly BangumiRelatedViewModel model;
    private readonly IImagePipeline images;
    private readonly Func<string, Task> openLink;
    private ImmutableArray<RelatedWorkCard> renderedRows;
    private (RelatedWorksPage Page, string? Work, string? Revision,
        DateTimeOffset? Fetched)? renderedKey;
    private BangumiRelationIdentity? shownIdentity;
    private RelatedWorksPage page = RelatedWorksPage.Overview;
    private bool disposed;
    private long generation;
    private string? navigationFocusKey;
    private readonly Func<BangumiRelationIdentity, bool> currentIdentity;
    private Func<RelatedWorkCard, Task>? openMedia;
    private Func<RelatedWorkCard, Task>? openCatalog;

    internal Action? RefreshContext { get; set; }
    internal Action? PresentationChanged { get; set; }
    internal bool IsSettled => !model.IsBusy && !model.SemanticBusy && !model.GameIdentityBusy;

    internal RelatedWorksBrowseState CaptureBrowsing() =>
        new(page, navigationFocusKey, sources.IsExpanded, rawSources.IsExpanded);

    internal void RestoreBrowsing(RelatedWorksBrowseState state)
    {
        page = state.Page.Restore();
        navigationFocusKey = state.FocusKey;
        sources.IsExpanded = state.Sources;
        rawSources.IsExpanded = state.Evidence;
        Render();
    }

    internal BangumiRelatedView(IBangumiRelationsReader reader, IRelatedSemanticReader semantics,
        IRelatedGameIdentityReader identities, IImagePipeline pipeline,
        Func<string, Task> open, Func<BangumiRelationIdentity, bool> isCurrent,
        Func<RelatedWorkCard, Task> mediaDetail, Func<RelatedWorkCard, Task> catalogDetail)
    {
        images = pipeline;
        openLink = open;
        currentIdentity = isCurrent;
        model = new(reader, semantics, identities, isCurrent);
        model.PropertyChanged += OnState;
        openMedia = mediaDetail;
        openCatalog = catalogDetail;
        InitializeComponent();
        void BindFilter(ToggleButton button, RelatedWorksPage destination)
        {
            button.Click += (_, _) =>
            {
                button.IsChecked = true;
                Show(destination, focus: button == all);
            };
        }
        BindFilter(overview, RelatedWorksPage.Overview);
        BindFilter(all, RelatedWorksPage.List());
        foreach (var kind in Kinds)
        {
            var choice = new ToggleButton { Content = KindName(kind), Style = overview.Style };
            AutomationProperties.SetAutomationId(choice, "BangumiRelated" + kind);
            BindFilter(choice, RelatedWorksPage.List(kind));
            choices[kind] = choice;
            filters.Children.Add(choice);
        }
        rawSources.Expanding += (_, _) => rawSources.Content = RawEvidence();
        original.Click += async (_, _) =>
        {
            if (model.Identity is { } identity) await OpenSourceAsync(identity.SubjectId, identity);
        };
        reload.Click += async (_, _) =>
        {
            RefreshContext?.Invoke();
            model.ResumeEvidence(refreshGames: true);
            await model.RefreshAsync();
        };
        cancel.Click += (_, _) => model.Cancel();
        more.LoadNext = () =>
        {
            page = page.Next();
            Render(append: true);
            return Task.CompletedTask;
        };
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Deactivate();
        };
        Synchronize();
    }

    private static string KindName(BangumiRelationKind kind) => kind switch
    {
        BangumiRelationKind.Anime => "动画",
        BangumiRelationKind.Music => "音乐",
        BangumiRelationKind.Book => "书籍",
        _ => "游戏"
    };

    public void SetCatalog(WorkMetadata? work)
    {
        if (model.Catalog?.Id != work?.Id)
        {
            page = RelatedWorksPage.Overview;
            sources.IsExpanded = rawSources.IsExpanded = false;
        }
        model.SetCatalog(work);
    }

    public void SetContext(BangumiRelationIdentity? identity, string? reason)
    {
        model.SetContext(identity, reason);
        if (model is { IsExpanded: false }) _ = model.ExpandAsync();
    }

    public void CancelPending() => model.CancelPending();

    public void ResumeNavigation()
    {
        model.ResumeEvidence();
        Synchronize();
        if (model is { IsExpanded: true, State: BangumiRelatedState.Cancelled })
            _ = model.ExpandAsync();
    }

    public void Deactivate()
    {
        generation++;
        model.Deactivate();
    }

    private void OnState(object? sender, PropertyChangedEventArgs args) => Synchronize();

    private void Synchronize()
    {
        if (disposed) return;
        if (shownIdentity != model.Identity)
        {
            generation++;
            shownIdentity = model.Identity;
            page = RelatedWorksPage.Overview;
        }
        progress.IsActive = model.IsBusy;
        progress.Visibility = VisibilityFor.When(model.IsBusy);
        cancel.Visibility = VisibilityFor.When(model.CanCancel);
        status.Text = model.IsBusy || model.State is BangumiRelatedState.Failed or BangumiRelatedState.Cancelled
            ? model.Message
            : model.Result?.Warning ?? (model.State == BangumiRelatedState.Empty && model.CatalogRows.IsEmpty
                ? "暂无公开关联作品。"
                : "");
        status.Visibility = VisibilityFor.When(status.Text.Length > 0);
        actions.Visibility = VisibilityFor.When(model.IsBusy || status.Text.Length > 0);
        reload.IsEnabled = model.CanLoad;
        RenderSources();
        Render();
    }

    private void Show(RelatedWorksPage next, bool focus = false)
    {
        page = next;
        Render();
        if (focus && displayed.Count > 0) FocusKey(displayed[0].Item.Key);
    }

    private void Render(bool append = false)
    {
        if (disposed) return;
        var rows = model.Rows;
        var key = (page, model.Catalog?.Id, model.Catalog?.FetchedAt, model.Result?.Snapshot.FetchedAtUtc);
        if (renderedKey == key && renderedRows == rows && (rows.IsEmpty || displayed.Count > 0))
        {
            if (IsSettled) PresentationChanged?.Invoke();
            return;
        }

        bool keep = append && renderedRows == rows && renderedKey is { } prior && prior.Page.Next() == page;
        string? focusedKey = keep ? null : FocusedKey;
        if (!keep) ClearCards();
        renderedKey = key;
        renderedRows = rows;

        var byKind = rows.ToLookup(row => row.Kind);
        UpdateFilters(rows.Length, byKind);
        // Stable projection keys guarantee that an unchanged page keeps its entire prefix.
        var remaining = page.Cards(rows, byKind).Skip(displayed.Count);
        AppendCards(remaining, byKind.Count > 1 && page.Kind is null, keep);

        int total = page.Kind is { } kind ? byKind[kind].Count() : rows.Length;
        more.Update(page.Complete && total > displayed.Count ? page : null);
        if (!keep && displayed.Count > 0) InteractionMotion.EnterPage(groups);
        if (focusedKey is not null) FocusKey(focusedKey);
        PresentationChanged?.Invoke();
    }

    private void UpdateFilters(int total, ILookup<BangumiRelationKind, RelatedWorkCard> byKind)
    {
        heading.Text = page.Kind is { } selected
            ? $"关联{KindName(selected)} · {byKind[selected].Count()}"
            : page.Complete ? $"全部关联作品 · {total}" : $"关联作品 · {total}";
        bool hasFullList = total > RelatedWorksPage.Overview.Cards(model.Rows, byKind).Count();
        filterTrack.Visibility = VisibilityFor.When(page.Complete || hasFullList || byKind.Count > 1);
        overview.IsChecked = !page.Complete;
        all.Visibility = VisibilityFor.When(hasFullList || (page.Complete && page.Kind is null));
        all.IsChecked = page.Complete && page.Kind is null;
        all.Content = $"全部 {total}";
        AutomationProperties.SetName(all, $"查看全部关联作品，{total} 项");
        foreach (var (kind, button) in choices)
        {
            var count = byKind[kind].Count();
            button.Content = $"{KindName(kind)} {count}";
            button.Visibility = VisibilityFor.When(count > 0);
            button.IsChecked = page.Kind == kind;
            AutomationProperties.SetName(button, $"查看全部{KindName(kind)}关联，{count} 项");
        }
    }

    private void ClearCards()
    {
        groups.Children.Clear();
        displayed.Clear();
        visibleGroups.Clear();
        visibleFlows.Clear();
    }

    private void AppendCards(IEnumerable<RelatedWorkCard> rows, bool showKinds, bool animate)
    {
        var adding = rows.ToLookup(row => row.Kind);
        foreach (var kind in Kinds)
        {
            if (!adding.Contains(kind)) continue;
            // Only the full listing has semantic subheadings within a medium.
            foreach (var group in adding[kind].GroupBy(item => page.Complete ? item.GroupName : ""))
            {
                var flow = GetFlow(kind, group.Key, showKinds);
                foreach (var item in group)
                {
                    var revision = item.Bangumi is not null
                        ? model.Result?.Snapshot.FetchedAtUtc.ToString("O")
                        : model.Catalog?.FetchedAt;
                    var card = new RelatedWorkButton(item, KindName(kind), images, revision ?? "related");
                    card.Click += OnCard;
                    displayed.Add(card);
                    flow.Children.Add(card);
                    if (animate) InteractionMotion.RevealContent(card, .72f);
                }
            }
        }
    }

    private TagFlowPanel GetFlow(BangumiRelationKind kind, string group, bool showKinds)
    {
        if (visibleFlows.TryGetValue((kind, group), out var flow)) return flow;
        if (!visibleGroups.TryGetValue(kind, out var block))
        {
            block = new StackPanel { Spacing = 8 };
            if (showKinds)
            {
                var head = new TagFlowPanel { HorizontalSpacing = 10 };
                head.Children.Add(new TextBlock
                {
                    Text = KindName(kind),
                    FontSize = 18,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
                block.Children.Add(head);
            }
            groups.Children.Add(block);
            visibleGroups.Add(kind, block);
        }
        if (page.Complete)
            block.Children.Add(new TextBlock { Text = group, FontSize = 13, Opacity = .75 });
        flow = new TagFlowPanel
        {
            CardWidth = 286,
            FillRow = true,
            HorizontalSpacing = 14,
            VerticalSpacing = 14,
            CenterInlineItems = false
        };
        block.Children.Add(flow);
        visibleFlows.Add((kind, group), flow);
        return flow;
    }

    private async void OnCard(object sender, RoutedEventArgs args)
    {
        var item = ((RelatedWorkButton)sender).Item;
        navigationFocusKey = item.Key;
        var version = generation;
        try
        {
            if (item.Bangumi is not null && openMedia is not null) await openMedia(item);
            else if (item.Catalog is not null && openCatalog is not null) await openCatalog(item);
        }
        catch
        {
            if (!disposed && version == generation) ShowError("暂时无法打开这部作品，请重试。");
        }
    }

    private void ShowError(string error)
    {
        status.Text = error;
        status.Visibility = actions.Visibility = Visibility.Visible;
    }

    private void RenderSources()
    {
        int linked = model.Rows.Count(row => row.LinkedBangumiSubjectId is not null);
        var snapshot = model.Result?.Snapshot;
        catalogCount.Text = $"KunGal · {model.CatalogRows.Count(CatalogRelatedWorks.Eligible)} 项游戏关联";
        bangumiCount.Text = $"Bangumi · {model.Items.Length} 项跨媒体关联";
        SetLine(missingSource, model.State == BangumiRelatedState.NoIdentity && !string.IsNullOrWhiteSpace(model.Message)
            ? model.Message : null);
        SetLine(mergedCount, linked > 0 ? $"{linked} 项重复游戏已合并，详情使用 KunGal。" : null);
        SetLine(semanticWarning, model.SemanticWarning);
        SetLine(identityWarning, model.GameIdentityWarning);
        truncated.Visibility = VisibilityFor.When(snapshot?.Truncated == true);
        SetLine(unsupported, snapshot?.UnsupportedCount > 0 ? $"原站另有 {snapshot.UnsupportedCount} 项其他媒体类型。" : null);
        original.Visibility = reload.Visibility = VisibilityFor.When(model.Identity is not null);
        rawSources.Content = rawSources.IsExpanded ? RawEvidence() : null;

        static void SetLine(TextBlock line, string? text)
        {
            line.Text = text ?? "";
            line.Visibility = VisibilityFor.When(text is not null);
        }
    }

    private async Task OpenSourceAsync(string id, BangumiRelationIdentity? source = null)
    {
        var version = generation;
        try
        {
            await openLink("https://bgm.tv/subject/" + id);
        }
        catch
        {
            if (disposed || generation != version) return;
            if (source is null || model.Identity == source && currentIdentity(source))
                ShowError("未能打开来源网页。");
        }
    }

    private StackPanel RawEvidence()
    {
        var evidence = new StackPanel { Spacing = 16 };
        if (model.Result is not null)
            evidence.Children.Add(new TextBlock
            {
                Text = model.Message,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13
            });
        foreach (var item in model.Rows)
        {
            var entry = new StackPanel { Spacing = 6 };
            entry.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            entry.Children.Add(new TextBlock
            {
                Text = item.Label + " · " + item.Provider,
                TextWrapping = TextWrapping.Wrap
            });
            entry.Children.Add(new TextBlock
            {
                Text = item.Evidence,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontSize = 13,
                Opacity = .75
            });
            if (item.LinkedBangumiSubjectId is { } linkedId)
            {
                var link = new ExternalLinkButton { Content = "Bangumi 条目" };
                link.Click += async (_, _) => await OpenSourceAsync(linkedId);
                entry.Children.Add(link);
            }
            evidence.Children.Add(entry);
        }
        return evidence;
    }

    private string? FocusedKey =>
        XamlRoot is not null && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is RelatedWorkButton button
            && displayed.Contains(button) ? button.Item.Key : null;

    private void FocusKey(string key)
    {
        var version = generation;
        var target = displayed.FirstOrDefault(x => x.Item.Key == key);
        if (target is null) return;
        void Restore()
        {
            if (!disposed && version == generation && IsLoaded && target.IsLoaded &&
                displayed.Contains(target))
                target.Focus(FocusState.Programmatic);
        }
        void LoadedTarget(object sender, RoutedEventArgs args)
        {
            target.Loaded -= LoadedTarget;
            Restore();
        }
        if (target.IsLoaded)
            DispatcherQueue.TryEnqueue(Restore);
        else target.Loaded += LoadedTarget;
    }

    internal void RestoreNavigationFocus()
    {
        if (navigationFocusKey is { } key)
        {
            navigationFocusKey = null;
            FocusKey(key);
        }
    }

    public Task ExpandAsync() => model.ExpandAsync();

    public void Dispose()
    {
        disposed = true;
        generation++;
        model.PropertyChanged -= OnState;
        model.Dispose();
        RefreshContext = null;
        PresentationChanged = null;
        openMedia = null;
        openCatalog = null;
        ClearCards();
    }
}
