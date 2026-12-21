using System.Collections.Immutable;
using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

// The same validated document feeds desktop reading and the native game renderer.
public sealed partial class WalkthroughReaderView : Grid, IDisposable
{
    private const int PageSize = 60;
    private readonly WalkthroughViewModel model;
    private readonly Func<long> auth;
    private readonly DispatcherTimer scopeTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly WalkthroughGraphView flow = new() { Visibility = Visibility.Collapsed };
    private ImmutableArray<WalkthroughSummary> shownGuides = [];
    private WalkthroughDocument? shownDocument;
    private bool syncing;
    private bool disposed;
    private long authVersion;
    private int shownSteps = PageSize;
    private (WalkthroughDocument? Document, int Route, bool Graph, bool Original, int Count)? renderedRoute;
    private bool initialRead;
    private bool readingMoreSources;
    private bool listFallback;

    private bool ShowGraph => modes.SelectedItem == graphTab;
    public WalkthroughViewModel Model => model;

    public Func<string, Task>? OpenLink { get; set; }

    public WalkthroughReaderView(IWalkthroughReader reader, string? workId,
        Func<long> authGeneration, Func<bool>? sourceCurrent = null)
    {
        auth = authGeneration;
        authVersion = auth();
        model = new(reader, authGeneration, sourceCurrent);
        model.SetSource(workId);
        model.PropertyChanged += StateChanged;

        InitializeComponent();
        modes.SelectedItem = graphTab;
        SetRow(flow, 1);
        reading.Children.Add(flow);
        stepScroll.SizeChanged += (_, e) => documentPanel.Width = Math.Min(680, Math.Max(0, e.NewSize.Width - 18));
        map.SizeChanged += (_, e) => overview.Width = Math.Max(0, e.NewSize.Width - 16);
        SizeChanged += (_, _) => Reflow();

        sourceFlyout.Opening += (_, _) =>
        {
            sourceSummary.Text = attribution.Text;
            originalSource.IsEnabled = Safe(model.Document?.Summary.SourceUrl);
        };
        originalSource.Click += async (_, _) => await OpenSourceAsync();
        flow.ReadRequested += OpenStep;
        flow.FallbackRequested += () =>
        {
            listFallback = true;
            renderedRoute = null;
            RenderRoute();
        };
        read.Click += async (_, _) => await ReadAsync();
        guides.DropDownOpened += async (_, _) => await ReadRemainingSourcesAsync();
        cancel.Click += (_, _) => model.Cancel();
        guides.OptionChanged += async (_, _) =>
        {
            if (!syncing && guides.OptionIndex >= 0 && guides.OptionIndex < shownGuides.Length)
                await model.SelectAsync(shownGuides[guides.OptionIndex].Id);
        };
        routes.OptionChanged += (_, _) =>
        {
            if (!syncing)
            {
                shownSteps = PageSize;
                RenderRoute();
            }
        };
        modes.SelectionChanged += (_, _) =>
        {
            listFallback = false;
            if (!syncing) RenderRoute();
        };
        original.Toggled += (_, _) => RenderRoute();
        moreSteps.LoadNext = () =>
        {
            shownSteps += PageSize;
            RenderRoute();
            return Task.CompletedTask;
        };
        source.Click += async (_, _) => await OpenSourceAsync();
        ActualThemeChanged += (_, _) =>
        {
            renderedRoute = null;
            RenderRoute();
        };

        scopeTimer.Tick += (_, _) =>
        {
            if (!model.IsSourceCurrent && model.WorkId is not null)
            {
                model.SetSource(null);
                return;
            }
            if (authVersion == auth()) return;
            authVersion = auth();
            model.Invalidate();
        };
        Loaded += (_, _) => scopeTimer.Start();
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            scopeTimer.Stop();
            flow.Hide();
            if (model.Busy) model.Cancel();
        };
        Render();
    }

    private void Reflow()
    {
        bool narrow = ActualWidth < 660;
        bool inline = ActualWidth >= 860 && model.Document is not null && guides.Visibility == Visibility.Visible;
        guideBar.ColumnDefinitions[1].Width = inline ? new GridLength(342) : GridLength.Auto;
        guideBar.ColumnSpacing = inline ? 16 : 0;
        SetColumnSpan(guideCommands, inline ? 1 : 2);
        SetColumnSpan(guides, inline ? 1 : 2);
        SetColumn(guides, inline ? 1 : 0);
        SetRow(guides, inline ? 1 : 2);
        bool graph = ShowGraph;
        body.ColumnDefinitions[0].Width = narrow || graph ? new(0) : new(210);
        body.ColumnSpacing = narrow || graph ? 0 : 20;
        routePanel.Visibility = graph ? Visibility.Collapsed : Visibility.Visible;
        SetColumn(routePanel, narrow ? 1 : 0);
        SetRowSpan(routePanel, narrow ? 1 : 2);
        SetRow(reading, narrow && !graph ? 1 : 0);
        SetRowSpan(reading, narrow && !graph ? 1 : 2);
        routePanel.Orientation = narrow ? Orientation.Horizontal : Orientation.Vertical;
        routes.Header = narrow ? null : "路线段";
        routes.Width = narrow ? Math.Max(120, ActualWidth - 126) : double.NaN;
        attributionInfo.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        narrowAttribution.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        routeFacts.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        routePanel.Margin = new Thickness(0, 0, 0, narrow ? 10 : 0);
    }

    public async Task PrepareAsync()
    {
        if (disposed || initialRead || model.WorkId is null) return;
        initialRead = true;
        await ReadAsync();
    }

    private async Task OpenSourceAsync()
    {
        var url = model.Document?.Summary.SourceUrl;
        if (!Safe(url)) return;
        try
        {
            if (OpenLink is not null)
                await OpenLink(url!);
            else await Windows.System.Launcher.LaunchUriAsync(new Uri(url!));
        }
        catch
        {
            status.Text = "原攻略出处暂未能打开。";
        }
    }

    private async Task ReadAsync()
    {
        await model.RefreshAsync();
        if (!disposed && model.IsSourceCurrent && !model.Busy && model.Items.Length == 1 && model.Document is null)
            await model.SelectAsync(model.Items[0].Id);
    }

    private async Task ReadRemainingSourcesAsync()
    {
        if (readingMoreSources || disposed) return;
        readingMoreSources = true;
        try
        {
            while (guides.IsDropDownOpen && IsLoaded && model.IsSourceCurrent && !model.Busy &&
                model.NextCursor is { } cursor)
            {
                await model.NextAsync();
                if (model.NextCursor == cursor) break;
            }
        }
        finally
        {
            readingMoreSources = false;
            Render();
        }
    }

    private void StateChanged(object? sender, PropertyChangedEventArgs args) => Render();

    private void Render()
    {
        if (disposed) return;
        syncing = true;
        try
        {
            status.Text = model.Message;
            read.IsEnabled = !model.Busy && model.WorkId is not null;
            cancel.Visibility = model.Busy ? Visibility.Visible : Visibility.Collapsed;
            cancel.IsEnabled = model.Busy;
            read.Content = model.Document is null ? "读取攻略" : "重新读取";
            ShowSources();
            bool empty = model.Document is null;
            body.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            guideHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            SetRowSpan(guideBar, empty ? 2 : 1);
            guideBar.VerticalAlignment = empty ? VerticalAlignment.Center : VerticalAlignment.Top;
            guideCommands.HorizontalAlignment = empty ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            if (!ReferenceEquals(shownDocument, model.Document)) ShowDocument(model.Document);
            Reflow();
        }
        finally
        {
            syncing = false;
        }
    }

    private void ShowSources()
    {
        var incoming = model.Items;
        bool changed = !shownGuides.AsSpan().SequenceEqual(incoming.AsSpan());
        if (changed)
        {
            // Appending a page must not reset the selection in the open drop-down.
            bool append = !shownGuides.IsEmpty && incoming.AsSpan().StartsWith(shownGuides.AsSpan());
            if (!append) guides.Options.Clear();
            int start = append ? shownGuides.Length : 0;
            foreach (var guide in incoming.AsSpan()[start..])
            {
                var sourceName = GuideReadingText.SourceName(guide.Source);
                var language = CatalogReleaseFacts.LanguageCaption(guide.Language);
                guides.Options.Add($"{sourceName} · {language} · {guide.Release}");
            }
            shownGuides = incoming;
        }
        guides.IsEnabled = (!model.Busy || readingMoreSources) && !incoming.IsEmpty;
        guides.Visibility = incoming.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        if (changed && !incoming.IsEmpty) InteractionMotion.RevealContent(guides, .72f);
        guides.OptionIndex = SelectedFirstComboBox.FindOption(incoming, s => s.Id == model.SelectedId);
    }

    private void ShowDocument(WalkthroughDocument? document)
    {
        shownDocument = document;
        routes.Options.Clear();
        shownSteps = PageSize;
        if (document is not null)
        {
            var summary = document.Summary;
            attribution.Text = GuideReadingText.SourceName(summary.Source) + " · " + summary.Release +
                " · 更新 " + summary.UpdatedAt.Split('T')[0]
                + (document.GameHasHints ? "\n本游戏自带路线提示，可先使用游戏内提示。" : "");
            source.Visibility = Safe(summary.SourceUrl) ? Visibility.Visible : Visibility.Collapsed;
            foreach (var segment in document.Segments)
                routes.Options.Add(Section(document, segment) + " · "
                    + segment.From.Label.Display + " → " + segment.To.Label.Display);
            routes.OptionIndex = document.Segments.IsEmpty ? -1 : 0;
        }
        RenderRoute();
        if (document is not null) InteractionMotion.RevealContent(body, .72f);
    }

    private static string Section(WalkthroughDocument document, WalkthroughSegment segment) =>
        document.Sections.FirstOrDefault(s => s.Key == segment.Section)?.Title.Display ?? "路线";

    private void RenderRoute()
    {
        var key = (shownDocument, routes.OptionIndex, ShowGraph, original.IsOn, shownSteps);
        if (renderedRoute == key) return;
        var viewChanged = renderedRoute?.Graph != ShowGraph;
        int start = renderedRoute is { } previous && ReferenceEquals(previous.Document, shownDocument)
            && previous.Route == routes.OptionIndex && !previous.Graph && !ShowGraph
            && previous.Original == original.IsOn && previous.Count < shownSteps ? previous.Count : 0;
        renderedRoute = key;
        if (start == 0)
        {
            steps.Children.Clear();
            overview.Children.Clear();
        }
        stepScroll.Visibility = ShowGraph ? Visibility.Collapsed : Visibility.Visible;
        original.Visibility = ShowGraph ? Visibility.Collapsed : Visibility.Visible;
        map.Visibility = ShowGraph && listFallback ? Visibility.Visible : Visibility.Collapsed;
        flow.Visibility = ShowGraph && !listFallback ? Visibility.Visible : Visibility.Collapsed;
        Reflow();
        if (shownDocument is not { } document || routes.OptionIndex < 0 ||
            routes.OptionIndex >= document.Segments.Length)
        {
            moreSteps.Update(null);
            flow.Hide();
            return;
        }
        var segment = document.Segments[routes.OptionIndex];
        routeFacts.Text = segment.From.Label.Display + " → " + segment.To.Label.Display
            + (segment.From.Requirement is null ? "" : "\n解锁条件：先完成 " + segment.From.Requirement)
            + (segment.Condition.Display.Length > 0 ? "\n条件：" + segment.Condition.Display : "");
        if (ShowGraph)
        {
            moreSteps.Update(null);
            if (listFallback)
            {
                flow.Hide();
                DrawMap(document);
                InteractionMotion.EnterPage(map);
            }
            else
            {
                flow.Show(document, ActualTheme, segment.Section);
                if (viewChanged) InteractionMotion.EnterPage(flow);
            }
            return;
        }
        flow.Hide();
        ShowSteps(segment, start);
    }

    private void ShowSteps(WalkthroughSegment segment, int start)
    {
        int operation = segment.Steps.Take(start).Count(s => !GuideReadingText.IsHeading(s));
        for (int index = start; index < Math.Min(shownSteps, segment.Steps.Length); index++)
        {
            var step = segment.Steps[index];
            bool heading = GuideReadingText.IsHeading(step);
            if (!heading) operation++;
            var card = StepCard(step, heading, operation);
            AutomationProperties.SetAutomationId(card, "WalkthroughStep-" + index);
            steps.Children.Add(card);
            if (start > 0) InteractionMotion.RevealContent(card, .72f);
        }
        moreSteps.Update(shownSteps < segment.Steps.Length ? (segment.Key, shownSteps) : null);
        if (start == 0 && steps.Children.Count > 0) InteractionMotion.EnterPage(stepScroll);
    }

    private Border StepCard(WalkthroughStep step, bool heading, int operation)
    {
        var content = new StackPanel { Spacing = 6 };
        if (!heading)
            content.Children.Add(Text($"{operation:00}  {Kind(step.Kind)}"
                + (step.Achievement ? " · 成就相关" : ""), 12, true));
        content.Children.Add(Text(step.Text.Display.Length > 0
            ? step.Text.Display
            : step.Text.Original, heading ? 18 : 16,
            heading || step.Kind is "choice" or "save" or "load"));
        if (original.IsOn && step.Text.Display != step.Text.Original)
        {
            var sourceText = Text(step.Text.Original, 14);
            sourceText.Opacity = .75;
            content.Children.Add(sourceText);
        }
        if (!step.Alternatives.IsEmpty) content.Children.Add(Text("其他选项", 12));
        foreach (var alternative in step.Alternatives)
        {
            content.Children.Add(Text("· " + alternative.Display, 14));
            if (original.IsOn && alternative.Display != alternative.Original)
                content.Children.Add(Text(alternative.Original, 13));
        }
        return new Border
        {
            Child = content,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SurfaceStyle"],
            Padding = new Thickness(16, 12, 16, 14),
            Margin = new Thickness(0, heading ? 10 : 0, 0, 6)
        };
    }

    private void OpenStep(int route, int index)
    {
        if (shownDocument is not { } document || route < 0 || route >= document.Segments.Length
            || index < 0 || index > document.Segments[route].Steps.Length)
            return;
        syncing = true;
        try
        {
            routes.OptionIndex = route;
            modes.SelectedItem = bodyTab;
            shownSteps = index + PageSize;
        }
        finally
        {
            syncing = false;
        }
        RenderRoute();
        UpdateLayout();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (disposed || ShowGraph || routes.OptionIndex != route || !ReferenceEquals(document, shownDocument)) return;
            // One card per step, in source order. Headings also have a card.
            if (index < steps.Children.Count && steps.Children[index] is Border target)
            {
                var point = target.TransformToVisual((UIElement)stepScroll.Content)
                    .TransformPoint(new Windows.Foundation.Point());
                stepScroll.ChangeView(null, Math.Max(0, point.Y - 8), null, true);
            }
            else stepScroll.ChangeView(null, 0, null, true);
        });
    }

    private void DrawMap(WalkthroughDocument document)
    {
        var entries = WalkthroughOverview.Build(document);
        var children = entries.ToLookup(entry => entry.ParentIndex);

        FrameworkElement Branch(WalkthroughOverviewEntry entry, int depth)
        {
            var branch = new StackPanel();
            branch.Children.Add(RouteRow(document, entry.Index, depth));
            if (entry.ParentIndex is null && !entry.Sources.IsEmpty)
                branch.Children.Add(ReferenceLinks(document, entry));
            foreach (var child in children[entry.Index])
                branch.Children.Add(Branch(child, depth + 1));
            return branch;
        }

        foreach (var group in entries.GroupBy(e => document.Segments[e.Index].Section))
        {
            var section = new StackPanel { Spacing = 10 };
            var heading = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 0, 2) };
            heading.Children.Add(Label(Section(document, document.Segments[group.First().Index]), 19, true));
            var total = Label($"{group.Count()} 条路线段", 12);
            total.Opacity = .65;
            heading.Children.Add(total);
            section.Children.Add(heading);
            foreach (var root in group.Where(x => x.ParentIndex is null))
                section.Children.Add(Branch(root, 0));
            overview.Children.Add(section);
        }
        if (document.Segments.Length > entries.Length)
            overview.Children.Add(Text("此概览显示前 200 条路线段；全部路线仍可通过路线选择器阅读。", 13));
    }

    private Grid RouteRow(WalkthroughDocument document, int index, int depth)
    {
        var segment = document.Segments[index];
        var row = new Grid { ColumnSpacing = 10, Margin = new Thickness(Math.Min(depth, 3) * 14, 0, 0, 0) };
        row.DefineColumns(new(18), ResponsiveGrid.Star);
        var connector = new Grid { IsHitTestVisible = false };
        connector.Children.Add(new Border
        {
            BorderBrush = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["DividerBrush"],
            BorderThickness = new Thickness(1, 0, 0, 0),
            Margin = new Thickness(5, 0, 0, 0)
        });
        connector.Children.Add(new Border
        {
            Height = 1,
            Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["TextSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0),
            Opacity = .5
        });
        row.Children.Add(connector);
        var content = new StackPanel { Spacing = 5, IsHitTestVisible = false };
        string from = segment.From.Kind switch
        {
            "save" => "读取存档 · " + segment.From.Label.Display,
            "entry" or "start" => "起点 · " + segment.From.Label.Display,
            _ => "接续 · " + segment.From.Label.Display
        };
        content.Children.Add(Label(from, 12));
        content.Children.Add(Label(segment.To.Label.Display, 16, true));
        var conditions = string.Join(" · ", new[]
        {
            segment.From.Requirement is null ? null : "需先完成 " + segment.From.Requirement,
            segment.Condition.Display
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (conditions.Length > 0)
        {
            var condition = Label(conditions, 12);
            condition.Opacity = .8;
            content.Children.Add(condition);
        }
        var saves = segment.Steps.Where(x => x.Kind == "save").Select(x => x.Text.Display.Length > 0
            ? x.Text.Display
            : x.SaveKey).OfType<string>().Distinct().ToArray();
        string saved = saves.Length == 0
            ? ""
            : " · 存档：" + string.Join("、", saves.Take(3)) + (saves.Length > 3 ? $" 等 {saves.Length} 处" : "");
        var facts = Label($"{segment.Steps.Count(s => !GuideReadingText.IsHeading(s))} 个步骤" + saved, 12);
        facts.Opacity = .7;
        content.Children.Add(facts);
        content.Children.Add(Label("阅读步骤  →", 12));
        var button = new Button
        {
            Content = content,
            Padding = new Thickness(12, 10, 12, 10),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 0, 8)
        };
        AutomationProperties.SetAutomationId(button, "WalkthroughRoute-" + segment.Key);
        AutomationProperties.SetName(button,
            Section(document, segment) + "，" + from + "到" + segment.To.Label.Display + "，阅读步骤");
        button.Click += (_, _) => OpenStep(index, 0);
        SetColumn(button, 1);
        row.Children.Add(button);
        return row;
    }

    private StackPanel ReferenceLinks(WalkthroughDocument document, WalkthroughOverviewEntry entry)
    {
        var references = new StackPanel { Spacing = 2, Margin = new Thickness(28, 0, 0, 10) };
        if (entry.Sources.Length > 1) references.Children.Add(Label("同名存档有多个记录位置，请核对：", 12));
        foreach (var reference in entry.Sources.Take(8))
        {
            var sourceSegment = document.Segments[reference.SourceIndex];
            var label = Label((reference.Kind == "save"
                ? "存档出处："
                : "接续出处：") + Section(document, sourceSegment) + " · " + sourceSegment.To.Label.Display, 12);
            label.IsHitTestVisible = false;
            var link = new HyperlinkButton
            {
                Content = label,
                Padding = new Thickness(0, 2, 0, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(link, label.Text);
            link.Click += (_, _) => OpenStep(reference.SourceIndex, 0);
            references.Children.Add(link);
        }
        return references;
    }

    private static TextBlock Label(string value, double size, bool strong = false)
    {
        var text = Text(value, size, strong);
        text.IsTextSelectionEnabled = false;
        return text;
    }

    private static TextBlock Text(string value, double size, bool strong = false) => new()
    {
        Text = value,
        FontSize = size,
        FontFamily = new FontFamily(size <= 15 ? "Segoe UI" : "Microsoft YaHei UI"),
        FontWeight = strong ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true
    };

    private static string Kind(string kind) => kind switch
    {
        "save" => "存档",
        "load" => "读档",
        "choice" => "选择",
        "action" => "操作",
        _ => "提示"
    };

    private static bool Safe(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        scopeTimer.Stop();
        flow.Dispose();
        model.PropertyChanged -= StateChanged;
        model.Dispose();
    }
}
