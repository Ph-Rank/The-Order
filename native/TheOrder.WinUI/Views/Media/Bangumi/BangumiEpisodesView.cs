using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using TheOrder.Presentation;
using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

// Composition with an Expander avoids inheriting its theme target type. The
// containing detail page owns scrolling; episode rows do not create ScrollViewers.
public sealed class BangumiEpisodesView : Grid, IDisposable
{
    private readonly TextBlock sectionTitle;
    private readonly SmoothExpander section = Expand("分集目录 · Bangumi");
    private readonly StackPanel body = new() { Spacing = 12 }, rows = new() { Spacing = 8 };
    private readonly TextBlock notice = Text(13), provenance = Text(13, "保留 Bangumi 原始章节类型与同类排序；目录项数可能与作品集数不同。"),
        filterNotice = Text(12);
    private readonly LoadingMark progress = new() { Width = 32, Height = 32, Margin = new(0, 96, 0, 96) };
    private readonly TagFlowPanel filters = new() { HorizontalSpacing = 2, VerticalSpacing = 2 };
    private readonly Border filterTrack = new()
    {
        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SegmentTrack"],
        HorizontalAlignment = HorizontalAlignment.Left,
        Visibility = Visibility.Collapsed
    };
    private readonly Button refresh = Button("刷新目录"), cancel = Button("取消读取"), retry = Button("重试");
    private readonly ScrollPageFooter more = new();
    private readonly ExternalLinkButton source = new() { Content = "在 Bangumi 查看分集目录" };
    private readonly BangumiEpisodesViewModel model;
    private BangumiEpisode[]? shown;
    private int? shownType;
    private int shownCount;
    private readonly Dictionary<int, (BangumiEpisode Episode, BangumiEpisodeRowView View,
        Border Container)> renderedRows = [];
    private readonly Dictionary<int, TextBlock> groupHeadings = [];
    private readonly Dictionary<int, ToggleButton> filterButtons = [];
    private Task expanding = Task.CompletedTask;
    private bool disposed;

    internal BangumiEpisodesView(IBangumiEpisodesReader reader)
    {
        model = new(reader);
        AutomationProperties.SetAutomationId(this, "BangumiEpisodes");
        AutomationProperties.SetAutomationId(section, "BangumiEpisodesExpander");
        // One toolbar for the directory. Keep provenance with the source link at the end.
        var bar = new Grid { ColumnSpacing = 12 };
        bar.DefineColumns(ResponsiveGrid.Star, GridLength.Auto);
        var actions = new TagFlowPanel
        {
            HorizontalSpacing = 8,
            VerticalSpacing = 6,
            Children = { refresh, cancel, retry }
        };
        Grid.SetColumn(actions, 1);
        filterTrack.Child = filters;
        filterNotice.Style = provenance.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MetadataTextStyle"];
        bar.Children.Add(new TagFlowPanel
        {
            HorizontalSpacing = 12,
            VerticalSpacing = 6,
            MaximumItemWidth = double.PositiveInfinity,
            Children = { filterTrack, filterNotice }
        });
        bar.Children.Add(actions);
        body.Children.Add(bar);
        body.Children.Add(notice);
        body.Children.Add(progress);
        body.Children.Add(rows);
        body.Children.Add(more);
        body.Children.Add(provenance);
        body.Children.Add(source);
        sectionTitle = ActionHeading(section, "\uE8FD");
        section.Content = body;
        Children.Add(section);
        Visibility = Visibility.Collapsed;
        section.Expanding += async (_, _) =>
        {
            expanding = model.ExpandAsync();
            await expanding;
        };
        section.Collapsed += (_, _) => model.Cancel();
        refresh.Click += async (_, _) => await model.RefreshAsync();
        more.LoadNext = () => model.MoreAsync();
        retry.Click += async (_, _) => await model.RefreshAsync();
        cancel.Click += (_, _) => model.Cancel();
        source.Click += async (_, _) =>
        {
            if (model.SubjectId is { } id)
                await OpenSourceAsync(new Uri("https://bgm.tv/subject/" + id + "/ep"));
        };
        model.PropertyChanged += ModelChanged;
        Render();
    }

    internal string? SubjectId => model.SubjectId;

    public void SetSource(string? verifiedBangumiId)
    {
        if (disposed || verifiedBangumiId == SubjectId) return;
        section.IsExpanded = false;
        shown = null;
        renderedRows.Clear();
        model.SetSource(verifiedBangumiId);
        Render();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e) => Render();

    private void Render()
    {
        if (disposed) return;
        Visibility = model.SubjectId is not null ? Visibility.Visible : Visibility.Collapsed;
        sectionTitle.Text = model.Result is not null
            ? $"分集目录 · Bangumi · {model.Episodes.Length} / {model.Total} 项"
            : "分集目录 · Bangumi";
        progress.IsActive = model.IsBusy && model.Episodes.Length == 0;
        progress.Visibility = VisibilityFor.When(progress.IsActive);
        notice.Text = model.Message;
        notice.Visibility = notice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        refresh.IsEnabled = retry.IsEnabled = model.CanLoad;
        cancel.Visibility = model.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        retry.Visibility = model.State is BangumiEpisodesState.Failed or BangumiEpisodesState.Cancelled
            ? Visibility.Visible
            : Visibility.Collapsed;
        more.Update(model is { HasUnloadedEpisodes: true, AtDisplayLimit: false }
            ? (model.SubjectId, model.NextOffset) : null, model.IsBusy);
        source.IsEnabled = model.SubjectId is not null;
        if (!ReferenceEquals(shown, model.Episodes) || shownType != model.SelectedType)
            UpdateEpisodes();
        filterNotice.Text = model.HasUnloadedEpisodes
            ? $"已载入 {model.Episodes.Length} / {model.Total} 项；筛选仅作用于已载入章节。"
            : model.Result is not null ? $"显示 {shownCount} / {model.Episodes.Length} 项" : "";
        filterNotice.Visibility = filterNotice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateEpisodes()
    {
        var filterChanged = shownType != model.SelectedType;
        shownType = model.SelectedType;
        var displayed = model.VisibleEpisodes;
        shownCount = displayed.Length;
        if (!ReferenceEquals(shown, model.Episodes))
        {
            // Filtered rows stay alive. Only a new result can remove an episode.
            shown = model.Episodes;
            var ids = shown.Select(episode => episode.Id).ToHashSet();
            foreach (var stale in renderedRows.Keys.Where(id => !ids.Contains(id)).ToArray())
                renderedRows.Remove(stale);
        }

        var types = model.TypeFilters;
        UpdateFilters(types);
        var grouped = shownType is null && types.Length > 2;
        var elements = new List<UIElement>();
        if (displayed.Length == 0 && model.Result is not null && model.Episodes.Length > 0)
            elements.Add(Text(13, model.HasUnloadedEpisodes ? "已载入的章节中没有此类型。" : "当前目录没有此类型章节。"));
        int? group = null;
        foreach (var episode in displayed)
        {
            if (grouped && group != episode.Type)
            {
                elements.Add(GroupHeading(episode.Type));
                group = episode.Type;
            }
            elements.Add(EpisodeCard(episode, animate: !filterChanged));
        }
        Reconcile(rows.Children, elements);
        if (filterChanged && displayed.Length > 0) InteractionMotion.RevealContent(rows, .74f);
    }

    private void UpdateFilters(BangumiEpisodeTypeFilter[] types)
    {
        var chips = new List<UIElement>();
        foreach (var filter in types)
        {
            if (!filterButtons.TryGetValue(filter.Type ?? -1, out var chip))
            {
                chip = new ToggleButton { Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SegmentItem"] };
                AutomationProperties.SetAutomationId(chip,
                    "BangumiEpisodeFilter-" + (filter.Type?.ToString() ?? "all"));
                chip.Click += (_, _) =>
                {
                    if (model.SelectedType == filter.Type)
                        chip.IsChecked = true;
                    else model.SetType(filter.Type);
                };
                filterButtons.Add(filter.Type ?? -1, chip);
            }
            chip.Content = $"{filter.Caption} {filter.Count}";
            chip.IsChecked = filter.Type == shownType;
            AutomationProperties.SetName(chip, filter.Caption + "，已载入 " + filter.Count + " 项");
            chips.Add(chip);
        }
        Reconcile(filters.Children, chips);
        filterTrack.Visibility = VisibilityFor.When(chips.Count > 0);
    }

    private TextBlock GroupHeading(int type)
    {
        if (groupHeadings.TryGetValue(type, out var header)) return header;
        header = Text(14, BangumiEpisodeDisplay.TypeName(type));
        header.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        header.Margin = new(0, 6, 0, 2);
        return groupHeadings[type] = header;
    }

    private Border EpisodeCard(BangumiEpisode episode, bool animate)
    {
        if (renderedRows.TryGetValue(episode.Id, out var saved) && saved.Episode == episode)
            return saved.Container;

        var row = new BangumiEpisodeRowView(episode, OpenSourceAsync);
        if (saved.View?.WantsExpanded == true) row.Expand();
        var frame = new Border
        {
            Child = row,
            Padding = new(14, 12, 14, 12),
            CornerRadius = new(6),
            BorderThickness = new(1),
            BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["CardStrokeColorDefaultBrush"]
        };
        renderedRows[episode.Id] = (episode, row, frame);
        if (animate) InteractionMotion.RevealContent(frame, .72f);
        return frame;
    }

    private static void Reconcile(UIElementCollection current, List<UIElement> target)
    {
        var retained = target.ToHashSet();
        for (var i = current.Count - 1; i >= 0; i--)
            if (!retained.Contains(current[i])) current.RemoveAt(i);
        for (var i = 0; i < target.Count; i++)
        {
            var element = target[i];
            if (i < current.Count && ReferenceEquals(current[i], element)) continue;
            if (current.Contains(element)) current.Remove(element);
            current.Insert(i, element);
        }
    }

    private async Task OpenSourceAsync(Uri uri)
    {
        var id = model.SubjectId;
        var version = model.Version;
        if (id is null || disposed) return;
        try
        {
            if (!await Windows.System.Launcher.LaunchUriAsync(uri))
                throw new InvalidOperationException();
        }
        catch
        {
            if (!disposed && model.SubjectId == id && model.Version == version)
            {
                notice.Text = "Bangumi 暂时无法打开，请稍后重试。";
                notice.Visibility = Visibility.Visible;
            }
        }
    }

    private static Button Button(string value) => new()
    {
        Content = value,
        Padding = new(12, 6, 12, 6),
        HorizontalAlignment = HorizontalAlignment.Left
    };

    public async Task ExpandAsync()
    {
        if (model.SubjectId is null) return;
        // Reveal loading/cancel UI immediately, rather than making a jump action
        // appear unresponsive until the remote directory finishes loading.
        section.ExpandForNavigation();
        await expanding;
    }

    public bool FilterForFixture(int? type)
    {
        if (disposed || !BangumiEpisodeDisplay.ValidType(type)) return false;
        model.SetType(type);
        return true;
    }

    public bool ExpandEpisodeForFixture(int episodeId)
    {
        if (disposed || !renderedRows.TryGetValue(episodeId, out var row) ||
            !row.View.CanExpand || !ReferenceEquals(row.Container.Parent, rows))
            return false;
        row.View.Expand();
        return true;
    }

    public object Inspect()
    {
        var visible = rows.Children.OfType<Border>().Select(border => border.Child).OfType<BangumiEpisodeRowView>()
            .ToArray();
        var episodes = model.VisibleEpisodes;
        return new
        {
            SubjectId = model.SubjectId,
            Expanded = section.IsExpanded,
            State = model.State.ToString(),
            Count = model.Episodes.Length,
            Total = model.Total,
            Message = model.Message,
            CanMore = model.CanMore,
            SelectedType = model.SelectedType,
            DisplayedCount = episodes.Length,
            HasUnloaded = model.HasUnloadedEpisodes,
            Types = model.TypeFilters,
            ExpandedEpisodes = renderedRows.Values.Where(row => row.View.WantsExpanded)
                .Select(row => row.Episode.Id).Order().ToArray(),
            VisibleEpisodes = episodes.Select(x => new { x.Id, x.Type, x.Sort }).ToArray(),
            Links = visible.Select(row => InteractiveCardEvidence.Hit(row.SourceLink)).ToArray(),
            Rows = visible.Select(row => row.Evidence).ToArray()
        };
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        model.PropertyChanged -= ModelChanged;
        model.Dispose();
        rows.Children.Clear();
        filters.Children.Clear();
        renderedRows.Clear();
        groupHeadings.Clear();
        filterButtons.Clear();
        shown = null;
    }
}

// A shared page scroller, a readable title column, and separate source/detail actions.
// Provider prose stays verbatim: a staff list in the summary is not inferred as structured credits.
internal sealed class BangumiEpisodeRowView : Grid
{
    private readonly StackPanel prose = new()
    {
        Spacing = 12,
        MaxWidth = 760,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly MediaRowButton toggle = new("展开");
    private readonly TextBlock title;
    private readonly DisclosureBody detail = new();
    private readonly BangumiEpisode episode;
    internal bool WantsExpanded { get; private set; }
    private bool compact;

    internal ExternalLinkButton SourceLink { get; } = new() { Content = "原站" };
    internal bool CanExpand { get; }

    internal BangumiEpisodeRowView(BangumiEpisode episode, Func<Uri, Task> openSource)
    {
        this.episode = episode;
        ColumnSpacing = 14;
        RowSpacing = 4;
        ColumnDefinitions.Add(new() { Width = new(32) });
        ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        for (var i = 0; i < 4; i++) RowDefinitions.Add(new() { Height = GridLength.Auto });
        var number = Text(15, BangumiEpisodeDisplay.Number(episode));
        number.Opacity = .65;
        number.Margin = new(0, 3, 0, 0);
        AutomationProperties.SetName(number, BangumiEpisodeDisplay.TypeName(episode.Type) + " " + number.Text);
        Children.Add(number);
        title = Text(15, episode.Title.Length > 0 ? episode.Title : "暂无标题");
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        title.LineHeight = 23;
        SetColumn(title, 1);
        Children.Add(title);
        var facts = Text(12, string.Join("   ·   ", new[]
        {
            episode.AirDate,
            episode.Duration.Length > 0 ? episode.Duration : null
        }.Where(x => !string.IsNullOrEmpty(x))));
        facts.Opacity = .72;
        facts.Visibility = facts.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SetColumn(facts, 1);
        SetRow(facts, 1);
        Children.Add(facts);
        AutomationProperties.SetAutomationId(SourceLink, "BangumiEpisodeSource-" + episode.Id);
        AutomationProperties.SetName(SourceLink, title.Text + "，在 Bangumi 查看本集");
        ToolTipService.SetToolTip(SourceLink, "在 Bangumi 查看本集");
        SourceLink.Click += async (_, _) => await openSource(BangumiEpisodeDisplay.EpisodeUri(episode.Id));
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Top,
            Children = { toggle, SourceLink }
        };
        SetColumn(actions, 2);
        SetRowSpan(actions, 2);
        Children.Add(actions);
        if (episode.OriginalTitle.Length > 0 && episode.OriginalTitle != episode.Title)
            prose.Children.Add(Group("原标题", Text(14, episode.OriginalTitle)));
        if (episode.Summary.Length > 0)
        {
            var summary = Text(14, episode.Summary);
            summary.LineHeight = 24;
            prose.Children.Add(Group("本集说明 · 原文", summary));
        }
        CanExpand = prose.Children.Count > 0;
        toggle.Visibility = CanExpand ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetAutomationId(toggle, "BangumiEpisodeDescription-" + episode.Id);
        AutomationProperties.SetName(toggle, title.Text + " · 展开或收起原文与说明");
        detail.Children.Add(new Border
        {
            Child = prose,
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = 760,
            BorderThickness = new(0, 1, 0, 0),
            BorderBrush =
                (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["DividerBrush"],
            Padding = new(0, 12, 0, 2),
            Margin = new(0, 8, 0, 0)
        });
        SetColumn(detail, 1);
        SetColumnSpan(detail, 2);
        SetRow(detail, 3);
        Children.Add(detail);
        toggle.Click += (_, _) => SetExpanded(!detail.IsExpanded);
        void Reflow()
        {
            compact = ActualWidth < 520;
            SetColumn(actions, compact ? 1 : 2);
            SetRow(actions, compact ? 2 : 0);
            SetRowSpan(actions, compact ? 1 : 2);
            SetColumnSpan(title, compact ? 2 : 1);
            SetColumnSpan(facts, compact ? 2 : 1);
        }
        SizeChanged += (_, _) => Reflow();
        Reflow();
    }

    private void SetExpanded(bool value)
    {
        // A refresh may temporarily omit the synopsis. Keep the choice by episode ID.
        WantsExpanded = value;
        if (!CanExpand) return;
        detail.IsExpanded = value;
        toggle.ShowExpanded(value);
    }

    internal void Expand() => SetExpanded(true);

    private static StackPanel Group(string caption, TextBlock content)
    {
        var label = Text(12, caption);
        label.Opacity = .65;
        return new() { Spacing = 5, Children = { label, content } };
    }

    internal object Evidence => new
    {
        episode.Id,
        compact,
        expanded = detail.IsExpanded,
        width = ActualWidth,
        titleWidth = title.ActualWidth,
        titleSize = title.FontSize,
        proseWidth = prose.ActualWidth,
        source = InteractiveCardEvidence.Hit(SourceLink),
        toggle = CanExpand ? InteractiveCardEvidence.Hit(toggle) : null
    };
}
