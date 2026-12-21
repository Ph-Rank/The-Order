using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

internal sealed class BangumiGameView : RelatedMediaPage
{
    private readonly TextBlock title = new()
    {
        FontSize = 28,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true
    };
    private readonly TextBlock originalTitle = new()
    {
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        Opacity = .75
    };
    private readonly TextBlock media = new();
    private readonly TextBlock relation = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock provenance = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly LoadingMark progress = new() { Width = 18, Height = 18, IsActive = false };
    private readonly Button cancel = new() { Content = "取消读取", MinHeight = 32 };
    private readonly Button retry = new() { Content = "重试读取", MinHeight = 32 };
    private readonly Button refresh = new()
    {
        Content = "刷新资料",
        MinHeight = 32,
        HorizontalAlignment = HorizontalAlignment.Left
    };
    private readonly ExternalLinkButton source = new() { Content = "在 Bangumi 查看原站" };
    private readonly TagFlowPanel facts = new()
    {
        HorizontalSpacing = 20,
        VerticalSpacing = 8,
        MaximumItemWidth = 400,
        CenterInlineItems = false
    };
    private readonly TagFlowPanel actions = new() { HorizontalSpacing = 8, VerticalSpacing = 6 };
    private readonly CoverPresenter picture = new()
    {
        FallbackGlyph = "\uE7FC",
        Width = 136,
        Height = 182,
        PreserveEntireImage = true,
        ImageCornerRadius = 7,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top
    };
    private readonly Grid heading = new() { ColumnSpacing = 20 };
    private readonly Expander sources = MediaDetailControls.Expand("资料来源");
    private readonly Expander sourceEvidence = MediaDetailControls.Expand("详细证据");
    private readonly ScrollViewer scroll;
    private readonly BangumiSubjectDetailsViewModel model;
    private readonly Func<string, Task> openLink;
    private string? shownCover;
    private long generation;

    internal BangumiGameView(IBangumiSubjectDetailsReader subjects, IImagePipeline images, Func<string,
        Task> openExternal)
    {
        openLink = openExternal;
        picture.Pipeline = images;
        model = new(subjects);
        model.PropertyChanged += OnState;

        AutomationProperties.SetAutomationId(title, "RelatedMediaDetailTitle");
        AutomationProperties.SetAutomationId(media, "RelatedMediaDetailType");
        AutomationProperties.SetAutomationId(relation, "RelatedMediaDetailRelation");
        AutomationProperties.SetAutomationId(summary, "RelatedMediaDetailSummary");
        AutomationProperties.SetAutomationId(status, "RelatedMediaDetailStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(cancel, "RelatedMediaDetailCancel");
        AutomationProperties.SetAutomationId(retry, "RelatedMediaDetailRetry");
        AutomationProperties.SetAutomationId(refresh, "RelatedMediaDetailRefresh");
        AutomationProperties.SetAutomationId(source, "RelatedMediaDetailSource");
        AutomationProperties.SetAutomationId(sources, "RelatedMediaDetailSources");
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var coverFrame = MediaDetailControls.CoverFrame(picture);
        heading.DefineColumns(GridLength.Auto, ResponsiveGrid.Star);
        heading.Children.Add(coverFrame);
        var labels = new StackPanel { Spacing = 10, Children = { media, title, originalTitle, facts } };
        var overview = MediaDetailControls.MediaHeader(heading, labels, media, relation);
        actions.Children.Add(progress);
        actions.Children.Add(cancel);
        actions.Children.Add(retry);
        sourceEvidence.Content = provenance;
        sources.Content = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "作品与关系资料 · Bangumi", TextWrapping = TextWrapping.Wrap },
                source,
                refresh,
                sourceEvidence
            }
        };
        var body = new StackPanel
        {
            Spacing = 24,
            Children =
        {
            overview,
            new StackPanel { Spacing = 8, Children = { status, actions } },
            new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "简介",
                        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SectionTitleStyle"]
                    },
                    summary
                }
            },
            sources
        }
        };
        scroll = MediaDetailControls.DetailScroll(body);
        Children.Add(scroll);
        cancel.Click += (_, _) =>
        {
            model.Cancel();
            retry.Focus(FocusState.Programmatic);
        };
        retry.Click += async (_, _) => await RefreshAsync();
        refresh.Click += async (_, _) => await RefreshAsync();
        source.Click += async (_, _) => await OpenSourceAsync();
        SizeChanged += (_, _) =>
        {
            var narrow = ActualWidth < 520;
            picture.Width = narrow ? 96 : 122;
            picture.Height = narrow ? 136 : 168;
            heading.ColumnSpacing = narrow ? 14 : 24;
            title.FontSize = narrow ? 24 : 28;
        };
    }

    protected override Task OpenCoreAsync(BangumiRelationItem item, CancellationToken cancellation)
    {
        generation++;
        sources.IsExpanded = sourceEvidence.IsExpanded = false;
        scroll.ChangeView(null, 0, null);
        shownCover = null;
        picture.SourceKey = null;
        return model.OpenAsync(item, cancellation);
    }

    private void OnState(object? sender, PropertyChangedEventArgs args)
    {
        if (Active)
        {
            generation++;
            Synchronize();
        }
    }

    private BangumiSubjectDetails? displayedDetails;

    private void Synchronize()
    {
        var item = model.Item;
        var details = model.Result?.Details;
        var reveal = details is not null && !ReferenceEquals(details, displayedDetails);
        displayedDetails = details;
        title.Text = details?.Title ?? item?.Title ?? "关联作品";
        originalTitle.Text = details?.OriginalTitle ?? item?.OriginalTitle ?? "";
        originalTitle.Visibility = VisibilityFor.When(originalTitle.Text.Length > 0 &&
            originalTitle.Text != title.Text);
        media.Text = item is null ? "" : "游戏";
        var rawRelation = string.IsNullOrWhiteSpace(item?.Relation) ? "未标明关系类型" : item.Relation;
        var displayRelation = string.IsNullOrWhiteSpace(RelationLabel) ? rawRelation : RelationLabel;
        relation.Text = OriginTitle.Length == 0
            ? "关联 · " + displayRelation
            : $"与《{OriginTitle}》的关联 · {displayRelation}";
        relation.Visibility = VisibilityFor.When(item is not null);
        summary.Text = details?.Summary ?? "";
        if (summary.Parent is FrameworkElement summarySection)
            summarySection.Visibility = VisibilityFor.When(summary.Text.Length > 0);
        facts.Children.Clear();
        if (details is not null)
        {
            if (!string.IsNullOrWhiteSpace(details.ReleaseDate)) AddFact("发行日期", details.ReleaseDate);
            if (!string.IsNullOrWhiteSpace(details.Platform)) AddFact("类型 / 平台", details.Platform);
            if (details.EpisodeCount is { } count)
                AddFact("章节数", count.ToString(CultureInfo.InvariantCulture));
            if (details.Score is { } score && details.RatingCount is { } votes)
                AddFact("Bangumi 评分", score.ToString("0.0", CultureInfo.InvariantCulture) + $"（{votes} 人）");
        }
        facts.Visibility = VisibilityFor.When(facts.Children.Count > 0);
        var cover = details?.CoverUrl ?? item?.CoverUrl;
        if (cover != shownCover)
        {
            shownCover = cover;
            picture.SourceKey = ImageAddress.Remote(cover,
                details?.FetchedAtUtc.ToString("O", CultureInfo.InvariantCulture) ?? "bangumi-relation");
        }
        MediaDetailControls.ShowText(status, model.Message);
        progress.IsActive = model.IsBusy;
        progress.Visibility = VisibilityFor.When(progress.IsActive);
        cancel.Visibility = VisibilityFor.When(model.CanCancel);
        cancel.IsEnabled = model.CanCancel;
        var needsRetry = model.State is MetadataState.Failed or MetadataState.Cancelled ||
            model.Result?.Warning is not null;
        retry.Visibility = VisibilityFor.When(needsRetry && model.CanLoad);
        retry.IsEnabled = model.CanLoad;
        actions.Visibility = VisibilityFor.When(progress.IsActive || retry.Visibility == Visibility.Visible);
        // Collapse the entire status container as well, so a successful read does
        // not leave an empty section's spacing above the summary.
        if (status.Parent is StackPanel statusPanel)
            statusPanel.Visibility = VisibilityFor.When(status.Visibility == Visibility.Visible ||
                actions.Visibility == Visibility.Visible);
        refresh.IsEnabled = model.CanLoad;
        source.IsEnabled = item is not null;
        var fetched = details is null
            ? ""
            : "\n资料读取时间 · " + details.FetchedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm",
                CultureInfo.InvariantCulture);
        var relationEvidence = string.IsNullOrWhiteSpace(RelationEvidence) ? "" : "\n关系说明 · " + RelationEvidence;
        provenance.Text = item is null
            ? "Bangumi 公开作品资料"
            : $"来源 · Bangumi\n作品编号 · {item.Id}\n原始关系标注 · {rawRelation}" + relationEvidence + fetched;
        if (reveal) InteractionMotion.EnterPage(scroll);
    }

    private void AddFact(string name, string value) => facts.Children.Add(new TextBlock
    {
        Text = name + " · " + value,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true
    });

    internal override Task RefreshAsync() => Active ? model.RefreshAsync() : Task.CompletedTask;
    internal override void Cancel() => model.Cancel();

    private async Task OpenSourceAsync()
    {
        var item = model.Item;
        var version = generation;
        if (!Active || item is null) return;
        try
        {
            await openLink(item.Url);
        }
        catch
        {
            if (Active && version == generation && model.Item == item)
            {
                status.Text = "未能打开 Bangumi 页面，请稍后重试。";
                status.Visibility = Visibility.Visible;
                if (status.Parent is StackPanel panel) panel.Visibility = Visibility.Visible;
            }
        }
    }

    protected override void OnLeave()
    {
        InteractionMotion.StopPage(scroll);
        generation++;
        model.Deactivate();
        picture.SourceKey = null;
        shownCover = null;
        progress.IsActive = false;
    }

    internal override object Report => new
    {
        active = Active,
        state = model.State.ToString(),
        subjectId = model.Item?.Id,
        kind = model.Item?.Kind.ToString(),
        title = title.Text,
        originalTitle = originalTitle.Text,
        relation = relation.Text,
        rawRelation = model.Item?.Relation,
        RelationLabel,
        RelationEvidence,
        originTitle = OriginTitle,
        summary = summary.Text,
        facts = facts.Children.OfType<TextBlock>().Select(x => x.Text).ToArray(),
        sourceUrl = model.Item?.Url,
        status = status.Text,
        fromCache = model.Result?.FromCache,
        stale = model.Result?.IsStale,
        canCancel = model.CanCancel,
        canRetry = retry.Visibility == Visibility.Visible,
        picture.HasImage,
        picture.SourceStatus,
        width = ActualWidth,
        coverWidth = picture.ActualWidth,
        titleWidth = title.ActualWidth,
        scrollOffset = scroll.VerticalOffset
    };

    protected override void Release()
    {
        model.PropertyChanged -= OnState;
        model.Dispose();
        picture.Pipeline = null;
    }
}
