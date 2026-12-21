using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

// One collapsed, read-only section inside the host's existing ScrollViewer.
public sealed class CatalogReleasesView : StackPanel, IDisposable
{
    private sealed record FilterOption(string? Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly Expander section = MediaDetailControls.Expand("发行与版本资料 · NextMoe");
    private readonly StackPanel body = new() { Spacing = 12 }, rows = new() { Spacing = 8 };
    private readonly TextBlock message = Text("", 14), count = Text("", 13);
    private readonly Button refresh = new() { Content = "刷新发行资料" }, cancel = new() { Content = "取消读取" },
        clear = new() { Content = "清除筛选" };
    private readonly SelectedFirstComboBox kinds = Filter("发行类型", "CatalogReleasesKind"),
        languages = Filter("语言", "CatalogReleasesLanguage"), platforms = Filter("平台", "CatalogReleasesPlatform");
    private readonly ScrollPageFooter next = new();
    private readonly HashSet<string> expandedRows = new(StringComparer.Ordinal);

    internal CatalogReleasesViewModel Model { get; }
    private CatalogReleaseEdition[]? shownRows, filterRows;
    private string? shownWork;
    private bool syncing, disposed;
    private readonly Func<string, Task> openLink;

    internal CatalogReleasesView(ICatalogReleaseReader reader, Func<long> authGeneration, Func<string, Task> openLink)
    {
        this.openLink = openLink;
        Model = new(reader, authGeneration);
        Spacing = 10;
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(this, "CatalogReleases");
        AutomationProperties.SetAutomationId(section, "CatalogReleasesExpand");
        AutomationProperties.SetAutomationId(refresh, "CatalogReleasesRefresh");
        AutomationProperties.SetAutomationId(next, "CatalogReleasesPageFooter");
        AutomationProperties.SetAutomationId(cancel, "CatalogReleasesCancel");
        AutomationProperties.SetAutomationId(message, "CatalogReleasesStatus");
        AutomationProperties.SetAutomationId(clear, "CatalogReleasesClearFilters");
        AutomationProperties.SetAutomationId(count, "CatalogReleasesCount");
        var filters = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        filters.Children.Add(kinds);
        filters.Children.Add(languages);
        filters.Children.Add(platforms);
        filters.Children.Add(clear);
        body.Children.Add(filters);
        var actions = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
        actions.Children.Add(refresh);
        actions.Children.Add(cancel);
        body.Children.Add(actions);
        body.Children.Add(message);
        body.Children.Add(count);
        body.Children.Add(rows);
        body.Children.Add(next);
        MediaDetailControls.ActionHeading(section, "\uE8B7");
        section.Content = body;
        Children.Add(section);
        section.Expanding += async (_, _) =>
        {
            if (!syncing) await Model.ExpandAsync();
        };
        section.Collapsed += (_, _) =>
        {
            if (!syncing) Model.Collapse();
        };
        refresh.Click += async (_, _) => { await Model.RefreshAsync(); };
        next.LoadNext = Model.NextAsync;
        cancel.Click += (_, _) => Model.Cancel();
        clear.Click += (_, _) => Model.ClearFilters();
        kinds.OptionChanged += FilterChanged;
        languages.OptionChanged += FilterChanged;
        platforms.OptionChanged += FilterChanged;
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Model.Deactivate();
        };
        Model.PropertyChanged += StateChanged;
        Render();
    }

    internal bool ExpandRowForFixture(string releaseId)
    {
        var row = rows.Children.OfType<Expander>()
            .FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == "CatalogRelease-" + releaseId);
        if (row is null) return false;
        row.IsExpanded = true;
        return true;
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!syncing)
            Model.SetFilters((kinds.SelectedOption as FilterOption)?.Value,
                       (languages.SelectedOption as FilterOption)?.Value,
                (platforms.SelectedOption as FilterOption)?.Value);
    }

    private void StateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!disposed) Render();
    }

    private void Render()
    {
        Visibility = Model.WorkId is null ? Visibility.Collapsed : Visibility.Visible;
        syncing = true;
        section.IsExpanded = Model.Expanded;
        if (shownWork != Model.WorkId || Model.Items.Length == 0)
        {
            expandedRows.Clear();
            shownWork = Model.WorkId;
        }
        if (!ReferenceEquals(filterRows, Model.Items))
        {
            filterRows = Model.Items;
            kinds.OptionsSource = new[] { new FilterOption(null, UiText.Get("所有类型")) }
                .Concat(Model.Kinds.Select(value => new FilterOption(value, UiText
                .Get(CatalogReleaseFacts.KindCaption(value)) + (CatalogReleaseFacts.KindCaption(value) == "其他发行"
                ? " · " + value
                : "")))).ToArray();
            languages.OptionsSource = new[] { new FilterOption(null, UiText.Get("所有语言")) }
                .Concat(Model.Languages.Select(value => new FilterOption(value,
                    UiText.Get(CatalogReleaseFacts.LanguageCaption(value)) + " · " + value))).ToArray();
            platforms.OptionsSource = new[] { new FilterOption(null, UiText.Get("所有平台")) }
                .Concat(Model.Platforms.Select(value =>
                    new FilterOption(value, UiText.Get(CatalogReleaseFacts.PlatformCaption(value))))).ToArray();
        }
        Select(kinds, Model.KindFilter);
        Select(languages, Model.LanguageFilter);
        Select(platforms, Model.PlatformFilter);
        syncing = false;
        kinds.IsEnabled = languages.IsEnabled = platforms.IsEnabled = Model.Items.Length > 0;
        clear.IsEnabled = Model.HasFilters;
        var showMessage = Model.State != MetadataState.Ready || Model.Items.Length == 0
            || Model.Items.Length >= CatalogReleasesViewModel.MaximumRows && Model.NextCursor is not null;
        message.Text = showMessage ? UiText.Get(Model.Message) : "";
        message.Visibility = message.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        count.Text = Model.Loaded
            ? $"{UiText.Get("显示")} {Model.VisibleItems.Length} / {Model.Items.Length} {UiText
                .Get("条已载入发行")}" + (Model.NextCursor is not null
                ? UiText.Get(" · 尚有后续记录")
                : "")
            : "";
        refresh.IsEnabled = Model.CanLoad;
        next.Update(Model.Expanded && Model.Items.Length < CatalogReleasesViewModel.MaximumRows
            ? Model.NextCursor
            : null, Model.IsBusy);
        cancel.Visibility = Model.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        if (ReferenceEquals(shownRows, Model.VisibleItems)) return;
        var incoming = Model.VisibleItems;
        var append = shownRows is { Length: > 0 } previous && previous.Length <= incoming.Length
            && previous.SequenceEqual(incoming.Take(previous.Length));
        var start = append ? shownRows!.Length : 0;
        shownRows = incoming;
        if (!append) rows.Children.Clear();
        if (Model.Loaded && Model.HasFilters && incoming.Length == 0)
            rows.Children.Add(Text(Model.NextCursor is null ? "没有符合筛选条件的发行。" : "已载入记录中没有符合条件的发行。", 14));
        foreach (var row in incoming.Skip(start)) AddRow(row, append);
        if (!append && rows.Children.Count > 0) InteractionMotion.RevealContent(rows, .7f);
    }

    private void AddRow(CatalogReleaseEdition row, bool reveal)
    {
        var heading = new StackPanel
        {
            Spacing = 4,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var title = Text(string.IsNullOrWhiteSpace(row.Title) ? "发行标题未收录" : row.Title, 15);
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        heading.Children.Add(title);
        var facts = new List<string>
        {
            UiText.Get(CatalogReleaseFacts.KindCaption(row.Kind)),
            row.Date ?? UiText.Get("日期未收录")
        };
        if (row.Languages.Length > 0)
            facts.Add(string.Join(" / ",
                row.Languages.Select(value => UiText.Get(CatalogReleaseFacts.LanguageCaption(value)))));
        if (row.Platforms.Length > 0)
            facts.Add(string.Join(" / ", row.Platforms.Select(CatalogReleaseFacts.PlatformCaption)));
        var subtitle = Text(string.Join(" · ", facts), 13);
        subtitle.Opacity = .75;
        heading.Children.Add(subtitle);
        var card = new StackPanel { Spacing = 8 };
        if (!string.IsNullOrWhiteSpace(row.OriginalTitle) && row.OriginalTitle != row.Title)
            card.Children.Add(Text(row.OriginalTitle, 13));
        card.Children.Add(Text(UiText.Get("版本类型 · ") + UiText
            .Get(CatalogReleaseFacts.KindCaption(row.Kind)) + " · " + row.Kind, 13));
        card.Children.Add(Text(UiText.Get("语言 · ") + (row.Languages.Length > 0
            ? string.Join(" / ", row.Languages)
            : UiText.Get("未收录")), 13));
        card.Children.Add(Text(UiText.Get("平台 · ") + (row.Platforms.Length > 0
            ? string.Join(" / ", row.Platforms)
            : UiText.Get("未收录")), 13));
        card.Children.Add(Text(row.Engine is { } engine
            ? $"{UiText.Get("引擎")} · {engine.Title} · NextMoe {engine.Id}"
            : UiText.Get("该发行的引擎未收录"), 13));
        var refs = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        foreach (var reference in row.References)
        {
            var label = CatalogContentView.SiteName(reference.Source) + " · " + reference.Id;
            if (SafeSource(reference.Url))
            {
                var link = new ExternalLinkButton { Content = label };
                AutomationProperties.SetName(link, label + UiText.Get("，原始发行资料"));
                link.Click += async (_, _) =>
                {
                    var version = Model.Version;
                    var id = Model.WorkId;
                    try
                    {
                        await openLink(reference.Url!);
                    }
                    catch
                    {
                        if (!disposed && Model.Version == version && Model.WorkId == id)
                            message.Text = UiText.Get("原始发行资料暂时无法打开，可稍后重试。");
                    }
                };
                refs.Children.Add(link);
            }
            else refs.Children.Add(Text(label, 12));
        }
        if (refs.Children.Count > 0)
            card.Children.Add(refs);
        else card.Children.Add(Text("原始来源编号未收录", 12));
        var identity = Text($"{UiText.Get("目录发行")} {row.Id} · {UiText.Get("所属作品")} {row.WorkId}", 12);
        identity.Opacity = .72;
        card.Children.Add(identity);
        var entry = new SmoothExpander
        {
            Header = heading,
            Content = card,
            IsExpanded = expandedRows.Contains(row.Id),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        entry.Expanding += (_, _) => expandedRows.Add(row.Id);
        entry.Collapsed += (_, _) => expandedRows.Remove(row.Id);
        AutomationProperties.SetAutomationId(entry, "CatalogRelease-" + row.Id);
        AutomationProperties.SetName(entry, (row.Title ?? UiText.Get("发行标题未收录")) + "，" + string.Join("，", facts));
        rows.Children.Add(entry);
        if (reveal) InteractionMotion.RevealContent(entry, .72f);
    }

    private static void Select(SelectedFirstComboBox box, string? value) =>
        box.SelectedOption = box.PrimaryOptions.Cast<FilterOption>().FirstOrDefault(option => option.Value == value);

    private static SelectedFirstComboBox Filter(string name, string id)
    {
        var box = new SelectedFirstComboBox
        {
            MinWidth = 130,
            MaxWidth = 220,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetName(box, UiText.Get(name));
        AutomationProperties.SetAutomationId(box, id);
        return box;
    }

    private static bool SafeSource(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https"
        && uri.UserInfo.Length == 0 && uri.IsDefaultPort &&
        uri.Host is "vndb.org" or "bgm.tv" or "store.steampowered.com"
            or "erogamescape.dyndns.org" or "howlongtobeat.com" or "www.dlsite.com" or "www.getchu.com";

    private static TextBlock Text(string value, double size) => MediaDetailControls.Text(size, UiText.Get(value));

    internal object Evidence => new
    {
        workId = Model.WorkId,
        expanded = Model.Expanded,
        state = Model.State.ToString(),
        busy = Model.IsBusy,
        count = Model.Items.Length,
        visibleCount = Model.VisibleItems.Length,
        kind = Model.KindFilter,
        language = Model.LanguageFilter,
        platform = Model.PlatformFilter,
        visibleIds = Model.VisibleItems.Select(row => row.Id).ToArray(),
        expandedIds = expandedRows.ToArray(),
        next = Model.NextCursor,
        message = Model.Message,
        items = Model.Items.Select(row => new
        {
            row.Id,
            row.WorkId,
            row.Title,
            row.Kind,
            row.Date,
            row.Languages,
            row.Platforms,
            row.Engine,
            references = row.References.Select(reference => new { reference.Source, reference.Id }).ToArray()
        }).ToArray()
    };

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Model.PropertyChanged -= StateChanged;
        Model.Dispose();
    }
}
