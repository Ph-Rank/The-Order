using Microsoft.UI.Xaml.Automation;
using TheOrder.Presentation;

using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

// Reading the local schedule (and its optional refresh) only invalidates this section.
// Trailer playback is independent and never supplies full-episode links.
internal sealed class WatchLinksView : StackPanel
{
    private readonly SmoothExpander section = MediaDetailControls.Expand("正版观看");
    private readonly StackPanel body = new() { Spacing = 12 };
    private readonly TextBlock caption = Text(13), warning = Text(13);
    private readonly TextBlock dataStatus = Text(13);
    private readonly TagFlowPanel cards = new()
    {
        HorizontalSpacing = 10,
        VerticalSpacing = 8,
        CenterInlineItems = false,
        MaximumItemWidth = 340
    };
    private readonly StackPanel sourceBody = new() { Spacing = 10 };
    private readonly Expander sources = MediaDetailControls.Expand("观看链接来源");
    private readonly BangumiWatchDataService reader;
    private readonly PageRequest pending = new();
    private AnimeWatchIdentity? identity;
    private AniListDetails? primary;
    private WatchDataQuery? lookup;
    private WatchLink[] combined = [];
    private WatchDataResult? mapping;
    private const WatchLinkSort sort = WatchLinkSort.BilibiliFirst;
    private bool disposed;

    public WatchLinksView(BangumiWatchDataService reader)
    {
        this.reader = reader;
        Visibility = Visibility.Collapsed;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetAutomationId(section, "WatchLinks");
        ActionHeading(section, "\uE774");
        section.Content = body;
        Children.Add(section);
        sources.Content = sourceBody;
        body.Children.Add(caption);
        body.Children.Add(cards);
        body.Children.Add(dataStatus);
        body.Children.Add(warning);
        body.Children.Add(sources);
        warning.Visibility = Visibility.Collapsed;
        cards.SizeChanged += (_, _) =>
        {
            if (cards.ActualWidth > 0)
                foreach (var card in cards.Children.OfType<FrameworkElement>())
                    card.MaxWidth = Math.Min(340, cards.ActualWidth);
        };
    }

    public void Clear() => Show(null, null, false);

    public void Show(WatchDataQuery? source, AniListDetails? details, bool allowLookup)
    {
        if (disposed) return;
        var current = source?.Identity;
        var query = allowLookup ? source : null;
        if (source is null) details = null;
        if (identity == current && ReferenceEquals(primary, details) && lookup == query) return;
        if (identity is null || current is null || !identity.Matches(current))
            section.IsExpanded = false;
        identity = current;
        primary = details;
        Visibility = VisibilityFor.When(current is not null);
        if (lookup == query)
        {
            Render(mapping);
            return;
        }

        lookup = query;
        pending.Cancel();
        Render(null);
        if (query is null) return;
        _ = pending.RunAsync(async token =>
        {
            async Task ReadAsync()
            {
                var result = await reader.ReadAsync(query, token);
                token.ThrowIfCancellationRequested();
                Render(result);
            }
            await ReadAsync();
            if (await reader.UpdateIfDueAsync(token)) await ReadAsync();
        }, error =>
        {
            if (error is not null and not OperationCanceledException)
                Render(new([], WatchDataMatch.NotRecorded, "放送数据暂不可读取，已保留其他来源的链接。", ""));
        });
    }

    private void Render(WatchDataResult? result)
    {
        mapping = result;
        cards.Children.Clear();
        sourceBody.Children.Clear();
        if (identity is null)
        {
            combined = [];
            return;
        }
        var data = AniListWatchLinksAdapter.From(identity, primary).Concat(mapping?.Links ?? []);
        combined = WatchLinks.Merge(identity,
            data.Where(x => x.Kind is WatchLinkKind.Playback or WatchLinkKind.Information), sort);
        var watching = combined.Where(x => x.Kind is WatchLinkKind.Playback or WatchLinkKind.Information).ToArray();
        caption.Text = watching.Length > 0 ? "收录播放入口与平台作品页；地区、订阅和当前版权以平台为准，来源收录不代表现在可播放。"
            : "暂未收录可靠的播放入口，可继续查看原站；这不代表作品没有正版资源。";
        dataStatus.Text = mapping?.Message ?? "";
        dataStatus.Visibility = dataStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var item in watching)
        {
            var content = new StackPanel
            {
                IsHitTestVisible = false,
                Spacing = 4,
                Children = { Text(15, item.Platform), Text(12, Region(item)) }
            };
            var link = new ExternalLinkButton
            {
                Content = content,
                Padding = new(12, 8, 12, 8),
                MaxWidth = cards.ActualWidth > 0 ? Math.Min(340, cards.ActualWidth) : 340
            };
            AutomationProperties.SetAutomationId(link, "WatchPlatform-" + WatchLinks.PlatformKey(item));
            var purpose = item.Kind == WatchLinkKind.Playback ? "播放入口" : "平台作品页，非直接播放链接";
            AutomationProperties.SetName(link, item.Platform + " · " + purpose + " · " + Region(item));
            ToolTipService.SetToolTip(link, purpose + "\n" + item.Url + (item.Notes is { Length: > 0 } notes
                ? "\n" + notes
                : ""));
            link.Click += async (_, _) => await OpenAsync(item.Url);
            cards.Children.Add(link);
        }
        foreach (var item in combined)
        {
            var record = new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    Text(14, item.Platform + " · " + Region(item)),
                    Text(13, (item.Kind == WatchLinkKind.Information
                        ? "平台作品页 · "
                        : "播放入口 · ") + Verification(item) + "；未核验当前播放权限")
                }
            };
            record.Children.Add(Link("打开原链接", item.Url));
            if (item.Notes is { Length: > 0 }) record.Children.Add(Text(12, item.Notes));
            foreach (var proof in item.Sources
                .Where(x => WatchLinks.Classify(x.Url, WatchLinkKind.Playback) != WatchLinkKind.Information))
            {
                record.Children.Add(Link(proof.Source, proof.Url));
                if (proof.DataVersion is { } version) record.Children.Add(Text(12, "数据版本 · " + version));
                record.Children.Add(Text(12, proof.Note));
            }
            sourceBody.Children.Add(record);
        }
        sources.Visibility = VisibilityFor.When(combined.Length > 0);
        if (cards.Children.Count > 0) InteractionMotion.RevealContent(cards, .72f);
    }

    private ExternalLinkButton Link(string text, string url)
    {
        var link = new ExternalLinkButton { Content = text };
        link.Click += async (_, _) => await OpenAsync(url);
        return link;
    }

    private async Task OpenAsync(string url)
    {
        try
        {
            if (!MediaLinks.SafeUrl(url) || !await Windows.System.Launcher.LaunchUriAsync(new Uri(url)))
                throw new InvalidOperationException();
        }
        catch
        {
            if (!disposed)
            {
                warning.Text = "暂时无法打开平台，请稍后重试。";
                warning.Visibility = Visibility.Visible;
            }
        }
    }

    internal object Evidence => new
    {
        identity,
        sort,
        links = combined,
        expanded = section.IsExpanded,
        visibleCards = section.IsExpanded ? cards.Children.Count : 0,
        totalCards = cards.Children.Count,
        sortControls = body.Children.OfType<SelectedFirstComboBox>().Count(),
        subtitles = cards.Children.OfType<Button>()
            .Select(x => (x.Content as StackPanel)?.Children.OfType<TextBlock>().LastOrDefault()?.Text).ToArray(),
        sourceDetailsExpanded = sources.IsExpanded,
        hitTargets = cards.Children.OfType<Button>().Select(InteractiveCardEvidence.Hit).ToArray(),
        mapping
    };

    public void Expand()
    {
        section.ExpandForNavigation();
        section.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = InteractionMotion.Enabled,
            VerticalAlignmentRatio = .05
        });
    }

    internal void ShowForFixture() => Expand();

    internal void CollapseForFixture()
    {
        section.IsExpanded = false;
        section.StartBringIntoView();
    }

    internal void SourcesForFixture()
    {
        section.IsExpanded = true;
        sources.IsExpanded = true;
        sources.StartBringIntoView();
    }

    public void Dispose()
    {
        Clear();
        disposed = true;
    }

    private static string Region(WatchLink value) => value.Regions.Length == 0 ? "未标注地区" : string
        .Join(" / ", value.Regions.Select(x => x switch
    {
        "CN" => "中国大陆",
        "HK" => "香港",
        "MO" => "澳门",
        "TW" => "台湾",
        "JP" => "日本",
        _ => x
    }));

    private static string Verification(WatchLink value) =>
        value.Verification == WatchLinkVerification.PageIdentityChecked
        ? "页面对应已核对"
        : value.Verification == WatchLinkVerification.UserSupplied ? "用户提供" : "来源收录";
}
