using TheOrder.Domain;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed record CatalogIncomingRelation(
    string OriginId, string OriginTitle, string Label, string RawRelation, string Evidence, string? SourceUrl);

// Read-only native browsing. All additions still use the existing explicit wishlist transaction.
public sealed partial class CatalogBrowserView : Grid, IImageHost
{
    private sealed record NavigationEntry(CatalogEntityRef Entity, CatalogIncomingRelation? Incoming,
        double ScrollOffset, RelatedWorksBrowseState? Related);

    private readonly CatalogViews views;
    private CatalogContentView? workContent;
    private GameVideoView? gameVideos;

    internal void SuspendGameVideos() => gameVideos?.Suspend();

    private void DisposeGameVideos()
    {
        gameVideos?.Dispose();
        gameVideos = null;
    }

    private readonly Stack<NavigationEntry> history = new();
    private readonly Grid catalogPage = new();
    private readonly TextBlock title = new() { Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["PageTitleStyle"] };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar progress = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private readonly StackPanel body = new() { Spacing = 20 };
    private readonly ScrollViewer scroll;
    private readonly DetailPosition position;
    private BannerView? hero;
    private bool stageAllowed, stageContrast;
    private MaterialMode stageMode = MaterialMode.Standard;

    public void SetStagePolicy(bool allowed, bool highContrast, MaterialMode mode)
    {
        stageAllowed = allowed;
        stageContrast = highContrast;
        stageMode = mode;
        hero?.SetPolicy(allowed, highContrast, mode);
    }

    internal object? HeroEvidence => hero?.Evidence;
    private readonly CatalogSelection selection;

    internal OnlineState DetailState => current?.Kind != CatalogEntityKind.Work ||
        !selection.Active ? OnlineState.Idle :
        selection.Entry is not null ? OnlineState.Loaded : catalogLoading ? OnlineState.Loading : OnlineState.Error;

    private CatalogEntityRef? current;
    private CatalogIncomingRelation? incoming;
    private CatalogEntityResults? results;
    private bool catalogLoading;

    internal object? ShelfEvidence => results?.ShelfEvidence;

    public IImagePipeline Images => views.Images;
    public Func<Task>? ReturnToSearch { get; set; }
    public Func<string, Task>? AddWishlist { get; set; }
    public bool CanGoBack => MediaActive || history.Count > 0;
    public CatalogEntityRef? Current => current;

    internal CatalogBrowserView(CatalogViews views, CatalogSelection? selection = null)
    {
        this.views = views;
        this.selection = selection ?? new(views.Online);
        catalogPage.DefineRows(GridLength.Auto, GridLength.Auto, ResponsiveGrid.Star);
        title.Margin = new Thickness(0, 0, 0, 16);
        catalogPage.Children.Add(title);
        var status = new StackPanel
        {
            Spacing = 8,
            Margin = new(0, 0, 0, 16),
            Visibility = Visibility.Collapsed,
            Children = { progress, message }
        };
        message.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            status.Visibility = string.IsNullOrEmpty(message.Text) ? Visibility.Collapsed : Visibility.Visible);
        SetRow(status, 1);
        catalogPage.Children.Add(status);
        scroll = MediaDetailControls.DetailScroll(body);
        SetRow(scroll, 2);
        catalogPage.Children.Add(scroll);
        Children.Add(catalogPage);
        mediaDetail = views.Media(url => current is null
            ? ExternalLinkButton.OpenBangumiSubjectAsync(url, "未能打开 Bangumi 页面。")
            : OpenBangumiSourceAsync(url));
        mediaDetail.Visibility = Visibility.Collapsed;
        Children.Add(mediaDetail);
        position = new(scroll, this, RestoreCatalogFocus);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(this, "CatalogBrowser");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(message,
            Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        // Preserve the live request if XAML delivers an old Unloaded after reattaching this page.
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Cancel();
        };
    }

    public Task OpenAsync(CatalogEntityRef entity, bool remember = true, CatalogIncomingRelation? incoming = null)
    {
        if (remember && current is not null && (current.Kind != entity.Kind || current.Id != entity.Id))
        {
            if (history.Count >= 32) history.Clear();
            history.Push(new(current, this.incoming, scroll.VerticalOffset, relatedWorks?.CaptureBrowsing()));
        }
        this.incoming = incoming;
        return LoadAsync(entity);
    }

    public async Task<bool> GoBackAsync()
    {
        if (MediaActive)
        {
            if (mediaDetail.GoBackMedia()) return true;
            if (current is null) return false;
            CloseMedia();
            return true;
        }
        if (!history.TryPop(out var previous)) return false;
        incoming = previous.Incoming;
        await LoadAsync(previous.Entity, restore: previous);
        return true;
    }

    internal Task ResumeAsync() => current is { } entity && !selection.Active
        ? LoadAsync(entity, restore: new(entity, incoming, scroll.VerticalOffset, null))
        : Task.CompletedTask;

    internal PageFadeEvidence? PageFade => InteractionMotion.PageEvidence(catalogPage);

    public void Reset()
    {
        Cancel();
        DisposeGameVideos();
        history.Clear();
        current = null;
        incoming = null;
        body.Children.Clear();
    }

    public void Cancel()
    {
        InteractionMotion.StopPage(catalogPage);
        results?.Stop();
        results = null;
        SuspendGameVideos();
        workContent?.DisposeReleases();
        workContent = null;
        selection.Cancel();
        position.Cancel();
        StopRelated();
        hero?.ReleaseBeforeLeave();
        hero = null;
        progress.Visibility = Visibility.Collapsed;
    }

    private async Task LoadAsync(CatalogEntityRef entity, bool refresh = false, NavigationEntry? restore = null)
    {
        Cancel();
        var cancellation = selection.Begin();
        catalogLoading = true;
        if (restore is not null) position.Restore(restore.ScrollOffset);
        current = entity;
        title.Text = CatalogLanguage.Name(entity);
        title.Visibility = Visibility.Visible;
        DisposeGameVideos();
        body.Children.Clear();
        message.Text = UiText.Get("正在读取资料…");
        progress.Visibility = Visibility.Visible;
        scroll.ChangeView(null, 0, null, true);
        InteractionMotion.EnterPage(catalogPage, restore is null ? PageMotion.Forward : PageMotion.Back);
        try
        {
            if (entity.Kind == CatalogEntityKind.Work)
            {
                // Search/list projections are not full details and may never overwrite the prepared cache.
                var cached = await selection.ReadAsync(views.Presentations, entity.Id, cancellation, refresh);
                if (cached is null || !selection.Accepts(cancellation)) return;
                ShowWork(entity, cached, restore?.Related, cancellation);
            }
            else if (!await ShowEntityAsync(entity, cancellation)) return;
            if (selection.Accepts(cancellation)) InteractionMotion.RevealContent(body, .72f);
        }
        catch (OperationCanceledException)
        {
            if (selection.Accepts(cancellation)) message.Text = UiText.Get("读取已取消。");
        }
        catch (OnlineException e)
        {
            if (selection.Accepts(cancellation)) Failure(e.Message, entity);
        }
        catch (Exception e)
        {
            if (selection.Accepts(cancellation))
            {
                App.TraceVisualFailure(e);
                Failure(UiText.Get("资料未能读取，请重试。"), entity);
            }
        }
        finally
        {
            if (selection.Token == cancellation)
            {
                catalogLoading = false;
                progress.Visibility = Visibility.Collapsed;
                if (!selection.Active)
                {
                    Cancel();
                    body.Children.Clear();
                    message.Text = UiText.Get("凭据已改变，请重新读取资料。");
                }
                else position.Resume();
            }
        }
    }

    private void ShowWork(CatalogEntityRef entity, CatalogPresentationEntry cached,
        RelatedWorksBrowseState? restore, CancellationToken cancellation)
    {
        var work = cached.Work;
        title.Text = work.Presentation is null ? work.Title : CatalogLanguage.Title(work);
        current = entity with { Id = work.Id, Name = title.Text };
        var banner = new BannerView(Images) { Browse = e => OpenAsync(e) };
        hero = banner;
        banner.SetPolicy(stageAllowed, stageContrast, stageMode);
        banner.SetPresentation(cached);
        title.Visibility = Visibility.Collapsed;
        body.Children.Add(banner);
        if (AddWishlist is not null)
        {
            var add = new Button { Content = UiText.Get("加入愿望单") };
            add.Click += async (_, _) =>
            {
                if (cancellation.IsCancellationRequested) return;
                if (!selection.Accepts(cancellation))
                {
                    message.Text = UiText.Get("凭据已改变，请重新读取。");
                    return;
                }
                await AddWishlist(work.Id);
            };
            body.Children.Add(add);
        }
        var content = new CatalogContentView();
        views.Bind(content, entity => OpenAsync(entity), OpenLinkAsync);
        var supplemental = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsTabStop = false
        };
        content.SupplementalHost = supplemental;
        gameVideos = views.Videos();
        gameVideos.SetSource(GameVideoSource.FromCatalog(cached.Work));
        content.BeforeTags = gameVideos;
        workContent = content;
        content.Sources = SourceLinks(cached.Work, banner.Choice);
        content.SetWork(cached.Work);
        body.Children.Add(content);
        // A readable title is not identity evidence. Resolve related
        // media only from the untouched provider detail snapshot.
        ShowRelated();
        if (restore is { } state) relatedWorks?.RestoreBrowsing(state);
        body.Children.Add(supplemental);
        message.Text = "";
        if (cached.NeedsPreparation())
            views.Presentations.Queue([work.Id], priority: true);
    }

    private async Task<bool> ShowEntityAsync(CatalogEntityRef entity, CancellationToken cancellation)
    {
        var detail = await views.Browse.EntityAsync(entity.Kind, entity.Id, cancellation);
        if (!selection.Accepts(cancellation)) return false;
        current = detail.Entity;
        title.Text = CatalogLanguage.Name(detail.Entity);
        var originalInfo = ShowEntityFacts(entity, detail);
        if (entity.Kind != CatalogEntityKind.Person)
        {
            CatalogShelfMembership? shelf = null;
            if (entity.Kind == CatalogEntityKind.Tag)
            {
                if (views.Library is not { Access: not LibraryAccess.InvalidInput } snapshot)
                {
                    Failure(UiText.Get("书架尚未成功读取，暂时无法区分相关作品。请在书架加载后重试。"), entity);
                    return false;
                }
                shelf = new(snapshot);
            }
            var pages = new CatalogEntityResults(detail.Entity, shelf, item => OpenAsync(item));
            results = pages;
            pages.Attach(body, () => LoadMoreAsync(pages, cancellation));
            await pages.AppendAsync(views, selection, cancellation);
            if (!selection.Accepts(cancellation)) return false;
            pages.ShowStatus(body, message);
        }
        if (originalInfo?.Visibility == Visibility.Visible) body.Children.Add(originalInfo);
        body.Children.Add(EntitySources(detail));
        message.Text = "";
        return true;
    }

    private ContentLanguageInfo? ShowEntityFacts(CatalogEntityRef entity, CatalogEntityDetail detail)
    {
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        var information = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var kind = entity.Kind switch
        {
            CatalogEntityKind.Character => "角色",
            CatalogEntityKind.Company => "公司",
            CatalogEntityKind.CreditName => "署名",
            CatalogEntityKind.Person => "人物",
            CatalogEntityKind.Tag => "标签",
            CatalogEntityKind.Engine => "引擎",
            CatalogEntityKind.Series => "系列",
            CatalogEntityKind.Trait => "角色特征",
            _ => "作品"
        };
        information.Children.Add(new TextBlock { Style = (Style)resources["MediaTypeStyle"], Text = UiText.Get(kind) });
        if (!detail.Facts.IsEmpty)
            information.Children.Add(new TextBlock
            {
                Tag = "entity-facts",
                LineHeight = 22,
                Text = string.Join("\n", detail.Facts),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        ContentLanguageInfo? originalInfo = null;
        if (detail.Description.Length > 0)
        {
            var selected = ContentLanguage.Catalog(new("NextMoe", entity.Kind.ToString(), entity.Id),
                "synopsis", detail.Introductions, detail.Description,
                detail.Entity.Names?.FirstOrDefault(x => x.Source == "original")?.Language);
            information.Children.Add(new MarkdownView
            {
                Text = selected.Text,
                Images = Images,
                OpenLink = OpenLinkAsync
            });
            originalInfo = new();
            originalInfo.Show(selected);
        }
        if (!detail.Related.IsEmpty)
        {
            var links = new TagFlowPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
            foreach (var item in detail.Related)
                links.Children.Add(item.Kind == CatalogEntityKind.Trait
                    ? CatalogTagChip.Create(CatalogLanguage.Name(item), item, e => OpenAsync(e))
                    : EntityLink(item));
            information.Children.Add(links);
        }
        var profile = new Grid();
        if (detail.Entity.ImageUrl is { } url)
        {
            profile.DefineColumns(GridLength.Auto, ResponsiveGrid.Star);
            profile.ColumnSpacing = 20;
            profile.Children.Add(MediaDetailControls.CoverFrame(new CoverPresenter
            {
                FallbackGlyph = detail.Entity.Kind switch
                {
                    CatalogEntityKind.Company => "\uE821",
                    CatalogEntityKind.Character or CatalogEntityKind.Person or CatalogEntityKind.CreditName => "\uE77B",
                    _ => null
                },
                SourceKey = ImageAddress.Remote(url, "entity"),
                Width = 124,
                Height = 154,
                PreserveEntireImage = true
            }));
            SetColumn(information, 1);
        }
        profile.Children.Add(information);
        body.Children.Add(new Border
        {
            Style = (Style)resources["SurfaceStyle"],
            Padding = new(20, 16, 20, 16),
            Child = profile
        });
        return originalInfo;
    }

    internal async void RefreshPrepared(string id)
    {
        if (current is not { Kind: CatalogEntityKind.Work } work || work.Id != id || hero is null || !selection.Active)
            return;
        var token = selection.Token;
        try
        {
            var cached = await selection.ReadAsync(views.Presentations, id, token);
            if (cached is null || !selection.Accepts(token)) return;
            gameVideos?.SetSource(GameVideoSource.FromCatalog(cached.Work));
            hero.SetPresentation(cached);
            if (workContent is { } content)
            {
                content.Sources = SourceLinks(cached.Work, cached.Banner);
                content.SetWork(cached.Work);
            }
            UpdateRelated();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            App.TraceVisualFailure(e);
        }
    }

    private void Failure(string text, CatalogEntityRef entity)
    {
        message.Text = text;
        var retry = new Button { Content = UiText.Get("重试"), HorizontalAlignment = HorizontalAlignment.Left };
        retry.Click += async (_, _) => await LoadAsync(entity);
        body.Children.Add(retry);
    }

    private HyperlinkButton EntityLink(CatalogEntityRef entity)
    {
        var button = new HyperlinkButton
        {
            Content = CatalogLanguage.Name(entity),
            Padding = new Thickness(0, 0, 12, 0)
        };
        button.Click += async (_, _) => await OpenAsync(entity);
        return button;
    }

    private UIElement EntitySources(CatalogEntityDetail detail)
    {
        var source = new StackPanel { Spacing = 8 };
        source.Children.Add(new TextBlock { Text = "NextMoe", TextWrapping = TextWrapping.Wrap });
        var links = new TagFlowPanel { HorizontalSpacing = 12, VerticalSpacing = 8 };
        foreach (var reference in detail.References.Where(r => r.Url is not null).DistinctBy(r => r.Url))
        {
            var url = reference.Url!;
            var name = reference.Source switch { "vndb" => "VNDB", "bangumi" => "Bangumi", _ => reference.Source };
            var link = new ExternalLinkButton { Content = name, Tag = url };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(link,
                "CatalogEntitySource-" + reference.Source);
            ToolTipService.SetToolTip(link, url);
            link.Click += async (_, _) => await OpenSourceAsync(url);
            links.Children.Add(link);
        }
        if (links.Children.Count > 0) source.Children.Add(links);
        return new SmoothExpander
        {
            Header = UiText.Get("资料来源"),
            Tag = "entity-sources",
            Content = source,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = false
        };
    }

    private UIElement SourceLinks(WorkMetadata work, BannerChoice? artwork)
    {
        var source = new StackPanel { Spacing = 8 };
        var refresh = new Button { Content = UiText.Get("刷新资料与图片"), HorizontalAlignment = HorizontalAlignment.Left };
        var reference = current is { Kind: CatalogEntityKind.Work } active && active.Id == work.Id
            ? active : new CatalogEntityRef(CatalogEntityKind.Work, work.Id, work.Title);
        refresh.Click += async (_, _) => await LoadAsync(reference, true,
            new(reference, incoming, scroll.VerticalOffset, relatedWorks?.CaptureBrowsing()));
        source.Children.Add(refresh);
        if (artwork?.ReferenceTitle is { } title)
            source.Children.Add(new TextBlock
            {
                Text = UiText.Get("横幅 CG · ") + title + UiText.Get("（关联版本）"),
                TextWrapping = TextWrapping.Wrap
            });
        else if (artwork?.Kind == ArtworkSources.VndbPromoKind)
            source.Children.Add(new TextBlock
            {
                Text = UiText.Get("横幅 · VNDB 发行宣传图"),
                TextWrapping = TextWrapping.Wrap
            });
        var row = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
        foreach (var link in CandidateDetailLinks.From(work))
        {
            var b = new ExternalLinkButton { Content = link.Title };
            b.Click += async (_, _) => await OpenSourceAsync(link.Url);
            row.Children.Add(b);
        }
        if (row.Children.Count > 0) source.Children.Add(row);
        if (CreateIncomingRelation() is { } relationship) source.Children.Add(relationship);
        return new SmoothExpander
        {
            Header = UiText.Get("资料与图片来源"),
            Content = source,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = false
        };
    }

    private SmoothExpander? CreateIncomingRelation()
    {
        if (incoming is not { } relation) return null;
        var label = string.IsNullOrWhiteSpace(relation.Label) ? UiText.Get("关联作品") : relation.Label;
        var heading = new TextBlock
        {
            Text = UiText.Format($"与《{relation.OriginTitle}》的关系：{label}"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(heading, "CatalogIncomingRelation");
        var evidence = new StackPanel { Spacing = 8 };
        var raw = new StackPanel { Spacing = 8 };
        raw.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(relation.RawRelation)
                ? UiText.Get("原始关系：来源未提供")
                : UiText.Format($"原始关系：{relation.RawRelation}"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        if (!string.IsNullOrWhiteSpace(relation.Evidence))
            raw.Children.Add(new TextBlock
            {
                Text = UiText.Format($"原始说明：{relation.Evidence}"),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        if (IncomingSourceUrl(relation.SourceUrl) is { } url)
        {
            var source = new ExternalLinkButton { Content = UiText.Get("KunGal 作品页") };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(source, "CatalogIncomingSource");
            source.Click += async (_, _) => await OpenSourceAsync(url);
            evidence.Children.Add(source);
        }
        evidence.Children.Add(new SmoothExpander
        {
            Header = UiText.Get("详细证据"),
            Content = raw,
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        });
        var details = new SmoothExpander
        {
            Header = UiText.Get("关系与来源"),
            Content = evidence,
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(details, "CatalogIncomingEvidence");
        evidence.Children.Insert(0, heading);
        return details;
    }

    private static string? IncomingSourceUrl(string? value)
    {
        const string prefix = "https://www.kungal.com/galgame/";
        if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var id = value[prefix.Length..];
        return CatalogIds.IsNextMoe(id) ? value : null;
    }

    public Task OpenLinkAsync(string url) => OpenSourceAsync(url, allowCatalogNavigation: true);

    private async Task OpenSourceAsync(string url, bool allowCatalogNavigation = false)
    {
        if (!MarkdownContent.AllowedLink(url)) return;
        if (allowCatalogNavigation && KunGalNavigation.TryEntity(url, out var entity))
        {
            await OpenAsync(entity);
            return;
        }
        var visit = selection.Token;
        try
        {
            if (!await Windows.System.Launcher.LaunchUriAsync(new Uri(url)) && selection.Accepts(visit))
                message.Text = UiText.Get("链接未能打开。");
        }
        catch
        {
            if (selection.Accepts(visit)) message.Text = UiText.Get("链接未能打开。");
        }
    }

    private async Task LoadMoreAsync(CatalogEntityResults pages, CancellationToken cancellation)
    {
        if (catalogLoading || !pages.CanLoadMore || !selection.Accepts(cancellation)) return;
        try
        {
            await pages.AppendAsync(views, selection, cancellation);
            if (selection.Accepts(cancellation)) pages.ShowStatus(body, message);
        }
        catch (OperationCanceledException) { }
        catch (OnlineException e)
        {
            if (selection.Accepts(cancellation)) message.Text = e.Message;
        }
        catch (Exception)
        {
            if (selection.Accepts(cancellation)) message.Text = UiText.Get("更多作品未能读取，请重试。");
        }
    }
}
