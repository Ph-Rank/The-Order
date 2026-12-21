using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using TheOrder.Presentation;

using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

internal sealed class BookReadingView : StackPanel, IDisposable
{
    private readonly TextBlock sectionTitle;
    private readonly Expander section = Expand("阅读与购买");
    private readonly Expander sources = Expand("资料与来源");
    private readonly StackPanel entries = new() { Spacing = 12 }, evidence = new() { Spacing = 8 };
    private readonly TextBlock status = Text(13);
    private readonly Button refresh = new() { Content = "刷新入口" }, cancel = new()
    {
        Content = "取消读取",
        Visibility = Visibility.Collapsed
    };
    private readonly BookReadingViewModel model;
    private bool syncing, disposed;

    internal BookReadingView(AniListService aniList, IBangumiSubjectDetailsReader subjects)
    {
        model = new(aniList, subjects, aniList);
        model.PropertyChanged += Changed;
        AutomationProperties.SetAutomationId(section, "BookReadingExpand");
        AutomationProperties.SetAutomationId(sources, "BookReadingSources");
        AutomationProperties.SetAutomationId(refresh, "BookReadingRefresh");
        AutomationProperties.SetAutomationId(cancel, "BookReadingCancel");
        AutomationProperties.SetAutomationId(status, "BookReadingStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        sources.Content = new StackPanel { Spacing = 10, Children = { refresh, evidence } };
        sectionTitle = ActionHeading(section, "\uE82D");
        section.Content = new StackPanel { Spacing = 12, Children = { status, entries, cancel, sources } };
        Children.Add(section);
        section.Expanding += async (_, _) =>
        {
            if (!syncing) await model.ExpandAsync();
        };
        section.Collapsed += (_, _) =>
        {
            if (!syncing) model.Collapse();
        };
        refresh.Click += async (_, _) => await model.ExpandAsync(true);
        cancel.Click += (_, _) => model.Cancel();
        sources.Expanding += (_, _) => RenderEvidence();
        Visibility = Visibility.Collapsed;
    }

    public void SetSource(BookSource? source, AniListDetails? aniList, BangumiSubjectDetails? bangumi)
    {
        if (disposed) return;
        if (model.Source?.Fingerprint != source?.Fingerprint)
        {
            syncing = true;
            section.IsExpanded = false;
            syncing = false;
            sources.IsExpanded = false;
        }
        model.SetSource(source, aniList, bangumi);
        Visibility = source is null ? Visibility.Collapsed : Visibility.Visible;
        sectionTitle.Text = source?.Identity.Level is BookEntityLevel.Volume or BookEntityLevel.Publication
            ? "阅读与购买 · 当前卷册"
            : "阅读与购买";
    }

    private BookOutletSet? shown;
    private readonly TextBlock empty = Text(13, "暂未收录阅读或购买入口。");

    private void Changed(object? sender, PropertyChangedEventArgs args)
    {
        if (disposed) return;
        status.Text = model.Message;
        status.Visibility = VisibilityFor.When(model.Busy || model.Message.Length > 0);
        refresh.IsEnabled = model.CanLoad;
        cancel.Visibility = VisibilityFor.When(model.Busy);
        empty.Visibility = VisibilityFor.When(!model.Busy && model.Message.Length == 0);
        if (ReferenceEquals(shown, model.Outlets)) return;
        shown = model.Outlets;
        entries.Children.Clear();
        evidence.Children.Clear();
        if (model.Source is not { } current) return;
        var flow = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8, MaximumItemWidth = 430 };
        foreach (var link in shown.Links.Where(x => x.Kind != BookOutletKind.Information).OrderBy(x => x.Kind))
        {
            var caption = BookOutlets.KindName(link) + " · " + BookOutlets.LanguageName(link.Language);
            var scope = BookOutlets.ScopeName(link, current);
            var label = new StackPanel
            {
                Spacing = 3,
                IsHitTestVisible = false,
                Children = { Text(14, link.Platform), Text(12, caption) }
            };
            if (scope != "系列入口") label.Children.Add(Text(12, scope));
            var button = new ExternalLinkButton { Content = label, Padding = new(12, 8, 12, 8), MaxWidth = 430 };
            var id = Sha256Hex.Utf8(BookOutlets.Key(link))[..16];
            AutomationProperties.SetAutomationId(button, "BookPlatform-" + id);
            AutomationProperties.SetName(button, link.Platform + " · " + caption + " · " + scope);
            ToolTipService.SetToolTip(button, scope + (link.Storefront is { } market
                ? "\n商店站点 · " + market + "（不代表可用地区）"
                : "") + "\n" + link.Url);
            button.Click += async (_, _) => await OpenAsync(link);
            flow.Children.Add(button);
        }
        entries.Children.Add(flow.Children.Count > 0 ? flow : empty);
        if (sources.IsExpanded) RenderEvidence();
        if (shown.Links.Length > 0) InteractionMotion.RevealContent(entries, .72f);
    }

    private void RenderEvidence()
    {
        if (shown is null || model.Source is null || evidence.Children.Count > 0) return;
        foreach (var link in shown.Links)
        {
            var row = new StackPanel { Spacing = 3 };
            if (link.Kind == BookOutletKind.Information)
            {
                var button = new ExternalLinkButton { Content = link.Platform + " · 资料来源" };
                button.Click += async (_, _) => await OpenAsync(link);
                row.Children.Add(button);
            }
            else row.Children.Add(Text(13, link.Platform + " · " + BookOutlets.KindName(link)));
            foreach (var proof in link.Sources)
            {
                row.Children
                    .Add(Text(12,
                        $"{proof.Identity.Provider} · {proof.Identity.Id} · {proof.Identity.Level} · {proof.Format} · {proof.FetchedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"));
                row.Children
                    .Add(Text(12, "原始类型 · " + proof.Original.Type + (proof.Original.Notes is { Length: > 0 } note
                    ? " · " + note
                    : "")));
                if (proof.CrossReference is { } crossReference) row.Children.Add(Text(12, crossReference));
            }
            row.Children.Add(Text(12, link.Url));
            evidence.Children.Add(row);
        }
        foreach (var group in shown.Excluded.GroupBy(x => x.Reason))
            evidence.Children.Add(Text(12, group.Key + " · " + group.Count() + " 项"));
        evidence.Children.Add(Text(12, "译本和地区可用性以平台为准。"));
    }

    private async Task OpenAsync(BookOutletLink link)
    {
        var version = model.Version;
        var source = model.Source?.Fingerprint;
        try
        {
            if (source is null || !model.Outlets.Links.Contains(link) || !MediaLinks.TryParse(link.Url, out var uri)
                || !await Windows.System.Launcher.LaunchUriAsync(uri))
                throw new InvalidOperationException();
        }
        catch
        {
            if (model.Version != version || model.Source?.Fingerprint != source) return;
            status.Text = "无法打开平台页面，请检查默认浏览器后重试。";
            status.Visibility = Visibility.Visible;
        }
    }

    internal object Evidence => new
    {
        source = model.Source?.Identity,
        expanded = section.IsExpanded,
        busy = model.Busy,
        links = model.Outlets.Links,
        excluded = model.Outlets.Excluded,
        status = status.Text,
        sourcesExpanded = sources.IsExpanded,
        visibleEntries = section.IsExpanded && entries.Children.Any(x => x.Visibility == Visibility.Visible) ? 1 : 0
    };

    public void Deactivate()
    {
        model.Deactivate();
        Visibility = Visibility.Collapsed;
    }

    public void Dispose()
    {
        if (disposed) return;
        Deactivate();
        disposed = true;
        model.PropertyChanged -= Changed;
        model.Dispose();
    }
}
