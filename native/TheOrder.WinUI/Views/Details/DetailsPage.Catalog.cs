using TheOrder.Domain;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class DetailsPage
{
    private readonly CatalogViews views;
    private readonly IPersonalBannerStore personalBanners;
    private readonly CatalogSelection catalog;

    private sealed record CatalogKey(string GameId, string? MetadataId, string? WorkId, string? FetchedAt,
        long Account);

    private CatalogKey? catalogIdentity;
    private readonly List<(CatalogKey Key, BannerChoice? Choice)> bannerSelections = [];
    private long catalogDataMilliseconds;
    private Control? browserReturnFocus;
    private readonly CatalogBrowserView browser;
    private readonly BangumiRelatedView BangumiRelated;

    private bool Browsing => RelatedMediaHost.Visibility == Visibility.Visible;

    private BangumiRelatedView ConfigureCatalog()
    {
        HeroFacts.Browse = OpenCatalogAsync;
        views.Bind(RichCatalog, OpenCatalogAsync, OpenCatalogLinkAsync);
        PersonalNotesText.Images = Images;
        PersonalNotesText.OpenLink = OpenCatalogLinkAsync;
        (ReviewHost.Content as RecognitionReview)?.ConfigureCatalog(OpenCatalogLinkAsync);
        HeroStage.AdaptiveLandscape = true;
        RelatedMediaHost.Content = browser;
        GameVideosHost.Content = gameVideos;
        var related = views.Related(OpenBangumiLinkAsync,
            identity => IsLoaded && ViewModel.Page == WorkspacePage.Details && !ViewModel.IsDetailsLoading
                && !Browsing && ReadBangumiIdentity(out _) == identity,
            OpenRelatedMediaAsync, OpenRelatedCatalogAsync);
        related.RefreshContext = SynchronizeBangumi;
        related.Name = "BangumiRelated";
        RelatedWorksSection.Children.Add(related);
        return related;
    }

    private void SynchronizeCatalog(GameDetails? detail)
    {
        var identity = detail is null
            ? null
            : new CatalogKey(detail.Id, detail.WorkId, detail.CatalogWorkId, detail.Metadata?.FetchedAt,
                views.Generation);
        if (catalogIdentity == identity && catalog.Active) return;
        var sameWork = identity is not null && catalogIdentity == identity;
        CancelCatalog();
        catalogIdentity = identity;
        var warm = bannerSelections.Find(entry => entry.Key == identity);
        heroPresentation.SetPending(warm.Key is null);
        SetHeroArtwork(warm.Choice);
        if (!sameWork)
        {
            catalogDataMilliseconds = 0;
            BangumiRelated.SetCatalog(detail?.Metadata);
            RichCatalog.SetWork(detail?.Metadata);
            SetCatalogStatus("");
        }
        HeroFacts.SetWork(RichCatalog.RenderedWork, detail?.Entry.Name);
        if (identity is not null && IsLoaded)
            _ = LoadCatalogAsync(identity);
        else heroPresentation.SetPending(false);
    }

    internal void RefreshPersonalBanner(string gameId)
    {
        bannerSelections.RemoveAll(entry => entry.Key.GameId == gameId);
        if (!IsLoaded || ViewModel.Draft?.Source.Id != gameId) return;
        catalogIdentity = null;
        SynchronizeCatalog(ViewModel.Draft.Source);
    }

    public void CancelCatalog()
    {
        gameVideos.Suspend();
        catalog.Cancel();
        ResetBrowsing();
        BangumiRelated.CancelPending();
    }

    internal void ResetBrowsing()
    {
        if (!Browsing) return;
        browser.Reset();
        RelatedMediaHost.Visibility = Visibility.Collapsed;
        InteractionMotion.EnterPage(DetailsRoot, PageMotion.Back);
        SynchronizeBangumi();
        BangumiRelated.ResumeNavigation();
        HeroStage.Reattach();
        BangumiRelated.RestoreNavigationFocus();
        var focus = browserReturnFocus;
        browserReturnFocus = null;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded && !Browsing && focus?.IsLoaded == true) focus.Focus(FocusState.Programmatic);
        });
    }

    internal async Task<bool> GoBackCatalogAsync()
    {
        if (!Browsing) return false;
        if (!await browser.GoBackAsync()) ResetBrowsing();
        return true;
    }

    private async void OnRetryCatalog(object sender, RoutedEventArgs e)
    {
        if (catalogIdentity is { WorkId: not null } key) await LoadCatalogAsync(key, refresh: true);
    }

    internal void RefreshPrepared(string id)
    {
        bannerSelections.RemoveAll(entry => entry.Key.WorkId == id && entry.Choice?.Kind != "local");
        browser.RefreshPrepared(id);
        if (IsLoaded && catalog.Active && catalogIdentity is { } key && key.WorkId == id)
            _ = LoadCatalogAsync(key, queuePreparation: false);
    }

    private void SetCatalogStatus(string message, bool retry = false)
    {
        CatalogReadStatus.Text = message;
        RetryCatalog.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        CatalogStatusRow.Visibility = VisibilityFor.Text(message);
    }

    private bool AcceptsCatalog(CatalogKey key, CancellationToken token) =>
        IsLoaded && catalog.Accepts(token) && key == catalogIdentity && key.Account == views.Generation
        && ViewModel.Draft?.Source.Id == key.GameId && ViewModel.Draft.Source.WorkId == key.MetadataId;

    private async Task LoadCatalogAsync(CatalogKey key, bool refresh = false, bool queuePreparation = true)
    {
        var token = catalog.Begin();
        if (refresh) SetCatalogStatus(UiText.Get("正在补充目录资料…"));
        try
        {
            // Let a local banner appear without waiting for the catalog. A late
            // catalog result may fill a gap but must never replace that banner.
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var personal = ReadPersonalBannerAsync(key, token);
            if (key.WorkId is null)
            {
                await personal;
                return;
            }

            var read = catalog.ReadAsync(views.Presentations, key.WorkId, token, refresh);
            await Task.WhenAll(personal, read);
            if (!AcceptsCatalog(key, token) || await read is not { } cached) return;
            if (queuePreparation && cached.NeedsPreparation())
                views.Presentations.Queue([key.WorkId], priority: true);
            catalogDataMilliseconds = timer.ElapsedMilliseconds;
            ShowCatalogWork(cached);
            var choice = await personal;
            if (choice is null) ShowBanner(key, cached.Banner);
            if (refresh) views.Presentations.Queue([key.WorkId]);
            ShowArtworkSource(choice ?? cached.Banner);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!AcceptsCatalog(key, token)) return;
            if (key.WorkId is null) App.TraceVisualFailure(e);
            else if (e is OnlineException)
                SetCatalogStatus(UiText.Get("已保留本地资料。") + e.Message, retry: true);
            else
            {
                App.TraceVisualFailure(e);
                SetCatalogStatus(UiText.Get("已保留本地资料，在线补充未完成。"), retry: true);
            }
        }
        finally
        {
            if (AcceptsCatalog(key, token)) heroPresentation.SetPending(false);
        }
    }

    private void ShowCatalogWork(CatalogPresentationEntry cached)
    {
        var work = cached.Work;
        if (RichCatalog.SetWork(work))
            InteractionMotion.RevealContent(RichCatalog, .74f);
        BangumiRelated.SetCatalog(work);
        HeroFacts.SetWork(work, ViewModel.Draft?.Source.Entry.Name);
        UpdateHeroFrame(HeroFrame.ActualWidth);
        SourceLinks.ItemsSource = CandidateDetailLinks.From(work).Select(l => new DetailSourceLink(l.Title, l.Url))
            .ToArray();
        SetCatalogStatus("");
    }

    private async Task<BannerChoice?> ReadPersonalBannerAsync(CatalogKey key, CancellationToken token)
    {
        string? local;
        try
        {
            local = await personalBanners.GetAsync(key.GameId, token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataIsolationException)
        {
            App.TraceVisualFailure(e);
            local = null;
        }
        var choice = local is null
            ? null
            : new BannerChoice(new(local), "", 1, "local", key.MetadataId ?? key.GameId);
        if ((choice is not null || key.WorkId is null) && AcceptsCatalog(key, token))
        {
            ShowBanner(key, choice);
            heroPresentation.SetPending(false);
        }
        return choice;
    }

    private void ShowBanner(CatalogKey key, BannerChoice? choice)
    {
        SetHeroArtwork(choice);
        bannerSelections.RemoveAll(entry => entry.Key.GameId == key.GameId);
        bannerSelections.Add((key, choice));
        if (bannerSelections.Count > 8) bannerSelections.RemoveAt(0);
    }

    private void ShowArtworkSource(BannerChoice? choice)
    {
        // Provenance stays inside the collapsed sources section, never on the CG overlay.
        var artworkSource = choice switch
        {
            null => UiText.Get("尚无合适横图。"),
            { Kind: "local" } => UiText.Get("个人本地横幅 · 原图"),
            { Kind: ArtworkSources.VndbPromoKind } => UiText.Get("横幅 · VNDB 发行宣传图"),
            { ReferenceTitle: { } sourceTitle } => UiText.Get("横幅 CG · ") + sourceTitle + UiText.Get("（关联版本）"),
            _ => UiText.Get("本版本横幅 CG")
        };
        ArtworkSourceText.Text = string.Join("\n", new[]
        {
            ViewModel.Draft?.Source.Relationship,
            ViewModel.Draft?.Source.CoverDescription,
            artworkSource
        });
    }

    private Task OpenCatalogAsync(CatalogEntityRef entity) => OpenCatalogWithRelationAsync(entity, null);

    private async void OnShowRelatedWorks(object sender, RoutedEventArgs args)
    {
        if (!IsLoaded || ViewModel.IsDetailsLoading || Browsing) return;
        RelatedWorksSection.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = InteractionMotion.Enabled,
            VerticalAlignmentRatio = .1
        });
        try
        {
            await BangumiRelated.ExpandAsync();
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
        }
    }

    private Task OpenRelatedCatalogAsync(RelatedWorkCard card) => card.Catalog is not { } entity ? Task.CompletedTask
        : OpenCatalogWithRelationAsync(entity, new CatalogIncomingRelation(ViewModel.Draft?.Source.Metadata?.Id ?? "",
            ViewModel.Draft?.Source.Entry.Name ?? "原作", card.Label, card.RawRelation, card.Evidence, card.Url));

    private Task OpenCatalogWithRelationAsync(CatalogEntityRef entity, CatalogIncomingRelation? incoming)
    {
        if (!IsLoaded) return Task.CompletedTask;
        EnterBrowser();
        return browser.OpenAsync(entity, false, incoming: incoming);
    }

    // Catalog and media replace the same area. Keep the draft and the original
    // focus target through nested navigation until we return to the game.
    private void EnterBrowser()
    {
        if (Browsing) return;
        browserReturnFocus = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) as Control;
        BangumiRelated.CancelPending();
        gameVideos.Suspend();
        HeroStage.ReleaseBeforeLeave();
        DetailsRoot.Visibility = Visibility.Collapsed;
        RelatedMediaHost.Visibility = Visibility.Visible;
    }

    private async Task OpenCatalogLinkAsync(string url)
    {
        if (KunGalNavigation.TryEntity(url, out var entity))
        {
            await OpenCatalogAsync(entity);
            return;
        }
        if (!MarkdownContent.AllowedLink(url) || !await Windows.System.Launcher.LaunchUriAsync(new Uri(url)))
            throw new InvalidOperationException("链接暂时无法打开。");
    }

    private Task OpenRelatedMediaAsync(RelatedWorkCard card)
    {
        if (card.Bangumi is not { } item || Browsing || !IsLoaded || ViewModel.IsDetailsLoading)
            return Task.CompletedTask;
        EnterBrowser();
        return browser.OpenMediaAsync(item, ViewModel.Draft?.Source.Entry.Name ?? "原作", card.Label, card.Evidence);
    }

    private static Task OpenBangumiLinkAsync(string url) =>
        ExternalLinkButton.OpenBangumiSubjectAsync(url, "未能打开 Bangumi 页面。");

    private BangumiRelationIdentity? ReadBangumiIdentity(out string reason)
    {
        reason = "请先打开一部书架作品。";
        if (ViewModel.Draft?.Source is not { } details) return null;
        var entry = views.Library?.Find(details.Id);
        if (entry is null)
        {
            reason = "当前作品已不在书架中，请返回书架后重新打开。";
            return null;
        }
        if (entry.Metadata?.Id != details.Metadata?.Id)
        {
            reason = "作品资料已变化，请重新打开详情后读取。";
            return null;
        }
        var lifecycle = details.Version.Epoch.ToString("N") + ":" + details.Version.Generation.ToString("N");
        return BangumiRelationIdentityResolver.TryCreate(entry, lifecycle, out var identity,
            out reason) ? identity! with
            {
                AccessScope = views.BangumiScope
            } : null;
    }

    private void SynchronizeBangumi()
    {
        if (!IsLoaded || ViewModel.IsDetailsLoading)
        {
            BangumiRelated.Deactivate();
            return;
        }
        if (Browsing) return;
        var identity = ReadBangumiIdentity(out var reason);
        BangumiRelated.SetContext(identity, reason);
    }

    public void DisposeBangumi()
    {
        RichCatalog.DisposeReleases();
        gameVideos.Dispose();
        BangumiRelated.Dispose();
        browser.DisposeRelated();
    }

    public void InvalidateBangumiAccess()
    {
        if (browser.RootMedia is not null)
            ResetBrowsing();
        else browser.InvalidateBangumiAccess();
        BangumiRelated.SetContext(null, "番组计划访问方式已变化，请重新打开作品。");
        if (IsLoaded && ViewModel.Page == WorkspacePage.Details) SynchronizeBangumi();
    }
}
