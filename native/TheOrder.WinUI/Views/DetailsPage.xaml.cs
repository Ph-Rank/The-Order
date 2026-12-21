using TheOrder.Presentation;
using TheOrder.Platform.Windows;

namespace TheOrder.WinUI.Views;

public sealed record DetailSourceLink(string Title, string Url);

public sealed partial class DetailsPage : Page, IImageHost
{
    public WorkspaceViewModel ViewModel { get; }
    public IImagePipeline Images { get; }
    public LaunchViewModel Launch { get; }
    public RecognitionViewModel Recognition { get; }
    private string? displayedGame, launchGame;
    private GameDetails? displayedDetail;
    private BannerChoice? heroArtwork;
    private readonly BannerPresentation heroPresentation;
    private readonly RatingAspectsEditor ratingEditor;
    private bool synchronizingReview;

    private int StatusOptionIndex(string status) => TheOrder.Domain.GameProgress.Ordered.IndexOf(status);

    private void SetStatusOptionIndex(int index)
    {
        var statuses = TheOrder.Domain.GameProgress.Ordered;
        if ((uint)index < (uint)statuses.Length && ViewModel.Draft is { } draft)
            draft.Status = statuses[index];
    }

    private readonly OnlineCoverSelectionClient coverSelection;

    private async void OnLaunchSettings(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedId is { } id) await shell.RunPageActionAsync(() => shell.Games.OpenLaunchSettingsAsync(id));
    }

    private async void OnSyncCollection(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(shell.Collections.PreviewCurrentCollectionAsync);

    private async void OnGameTools(object sender, RoutedEventArgs e) => await shell.RunPageActionAsync(async () =>
    {
        if (ViewModel.SelectedId is { } id && await shell.ResolveUnsavedAsync())
            await shell.Dialogs.OpenGameToolsAsync(id);
    });

    private async void OnRecognize(object sender, RoutedEventArgs e) => await shell.RunPageActionAsync(async () =>
    {
        if (ViewModel.SelectedId is { } id && await shell.ResolveUnsavedAsync())
            await Recognition.StartAsync([id], RecognitionMode.Reidentify);
    });

    private async void OnRefreshOnline(object sender, RoutedEventArgs e) => await shell.RunPageActionAsync(async () =>
    {
        if (!await shell.ResolveUnsavedAsync() || ViewModel.SelectedId is not { } id) return;
        if (!await views.Online.RefreshEntryAsync(id, shell.Collections.ConfirmCatalogRedirectAsync)) return;
        if (ViewModel.SelectedId != id || ViewModel.Draft?.Source.CatalogWorkId is not { } fresh) return;
        await views.Presentations.GetAsync(fresh, refresh: true);
        views.Presentations.Queue([fresh]);
        RefreshPrepared(fresh);
    });

    private async void OnRemoveWishlist(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedId is { } id) await shell.RunPageActionAsync(() => shell.RemoveFromLibraryAsync([id]));
    }

    private async void OnBanner(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => ChangePersonalBannerAsync(restore: false));

    private async void OnDefaultBanner(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => ChangePersonalBannerAsync(restore: true));

    private async void OnWorkCover(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(ChooseWorkCoverAsync);

    private async void OnDefaultCover(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => ChangeCoverAsync(restore: true));

    private async void OnInstallations(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(shell.Games.ManageInstallationsAsync);

    private async void OnOpenGameDirectory(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => shell.Games.OpenGameDirectoryAsync(false));

    private async void OnRelocateGameDirectory(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => shell.Games.OpenGameDirectoryAsync(true));

    private void OnLaunchMenuOpening(object sender, object e)
    {
        OpenDirectoryItem.Visibility = RelocateDirectoryItem.Visibility = VisibilityFor
            .When(!Launch.Installations.IsEmpty);
        RelocateDirectoryItem.IsEnabled = ViewModel.CanEdit;
        LaunchInstallationsMenu.Items.Clear();
        LaunchInstallationsMenu.IsEnabled = Launch.CanActivate;
        LaunchInstallationsMenu.Visibility = Launch.Installations.Length > 1
            ? Visibility.Visible
            : Visibility.Collapsed;
        var game = Launch.GameId;
        foreach (var installation in Launch.Installations
            .OrderByDescending(item => item.Id == Launch.SelectedInstallationId))
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = installation.Label,
                IsChecked = installation.Id == Launch.SelectedInstallationId
            };
            item.Click += async (_, _) => await shell.RunPageActionAsync(async () =>
            {
                if (game == Launch.GameId) await Launch.SelectAsync(installation.Id);
            });
            LaunchInstallationsMenu.Items.Add(item);
        }
    }

    private async void OnCover(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => ChangeCoverAsync(restore: false));

    private async void OnFinishEditing(object sender, RoutedEventArgs e) => await shell.RunPageActionAsync(async () =>
    {
        if (!ViewModel.IsDirty || await shell.ResolveUnsavedAsync())
        {
            SetEditing(false);
            EditDetailsButton.Focus(FocusState.Programmatic);
        }
    });

    private readonly MainWindow shell;
    private readonly FilesViewModel files;

    internal DetailsPage(MainWindow shell, FilesViewModel files, RecognitionViewModel recognition, IsolatedHeroFrameCache heroFrames,
        CatalogViews views, IPersonalBannerStore personalBanners, OnlineCoverSelectionClient coverSelection,
        NextMoeSettingsViewModel personalSync)
    {
        this.shell = shell;
        this.files = files;
        this.views = views;
        this.coverSelection = coverSelection;
        this.personalSync = personalSync;
        this.personalBanners = personalBanners;
        catalog = new(views.Online);
        browser = new(views)
        {
            ReturnToSearch = () =>
            {
                ResetBrowsing();
                return Task.CompletedTask;
            }
        };
        gameVideos = views.Videos();
        ViewModel = shell.ViewModel;
        Images = views.Images;
        Launch = shell.Games.Launch;
        Recognition = recognition;
        InitializeComponent();
        StatusEditor.OptionsSource = StatusNames.EditOptions();
        ratingEditor = new RatingAspectsEditor();
        RatingHost.Content = ratingEditor;
        RichCatalog.Sources = SourcesInfo;
        RichCatalog.BeforeTags = GameVideosHost;
        RichCatalog.SupplementalHost = CatalogSupplementalHost;
        HeroTitle.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            UpdateHeroFrame(HeroFrame.ActualWidth));
        ReviewHost.Content = new RecognitionReview(recognition, Images);
        // Current banner preference: no refraction; a lightly blurred, readable overlay.
        HeroStage.Variant = StageVariant.Unrefracted;
        HeroStage.AmbientSigma = 0;
        HeroStage.StageCornerRadius = 8;
        HeroStage.DecodeEdge = 1200;
        HeroStage.Images = Images;
        HeroStage.Plate = HeroPlate;
        HeroFallbackCover.Pipeline = Images;
        HeroFallbackCover.SourceStateChanged += UpdateArtworkAvailability;
        HeroStage.NaturalLandscape = true;
        HeroStage.FrameDiskCache = heroFrames;
        heroPresentation = new(HeroHost, HeroFrame, HeroStage, HeroPreview, HeroPreviewContent);
        heroPresentation.SetPending(true);
        BangumiRelated = ConfigureCatalog();
        SynchronizeBangumi();
        HeroStage.SourceChanged += () => UpdateHeroFrame(HeroFrame.ActualWidth);
        // Artwork polarity belongs to the plate's paint. Retheming the subtree would also
        // re-resolve inherited brushes shared with the rest of the window.
        HeroStage.ForegroundChanged += brush =>
        {
            HeroFacts.SetTextForeground(brush);
            if (brush is null)
            {
                HeroPersonalDivider.ClearValue(Border.BackgroundProperty);
                HeroFavoriteIcon.ClearValue(FontIcon.ForegroundProperty);
            }
            else
            {
                HeroPersonalDivider.Background = brush;
                HeroFavoriteIcon.Foreground = brush;
            }
            foreach (var text in new[] { HeroTitle, HeroStatusText, HeroRatingText, HeroPlayText, LastPlayedText })
                if (brush is null)
                    text.ClearValue(TextBlock.ForegroundProperty);
                else text.Foreground = brush;
        };
        Loaded += (_, _) =>
        {
            personalSync.PropertyChanged += OnPersonalSync;
            _ = RefreshPersonalFactsAsync();
            ViewModel.PropertyChanged += OnState;
            Recognition.PropertyChanged += OnRecognitionState;
            displayedDetail = null;
            SynchronizeHero();
            _ = SynchronizeLaunchAsync();
        };
        Unloaded += (_, _) =>
        {
            personalSync.PropertyChanged -= OnPersonalSync;
            personalFactsRead?.Cancel();
            ShowCloudFacts(null, "");
            ViewModel.PropertyChanged -= OnState;
            Recognition.PropertyChanged -= OnRecognitionState;
            Recognition.SelectForGame(null);
            launchGame = null;
            Launch.Leave();
            CancelCatalog();
        };
    }

    private void OnState(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.Draft) or nameof(WorkspaceViewModel.IsDetailsLoading))
            SynchronizeHero();
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedId)) _ = SynchronizeLaunchAsync();
    }

    private async Task SynchronizeLaunchAsync()
    {
        var selected = ViewModel.SelectedId;
        if (selected == launchGame && Launch.GameId == selected) return;
        launchGame = selected;
        await shell.RunPageActionAsync(async () =>
        {
            if (selected is null)
                Launch.Leave();
            else await Launch.OpenAsync(selected);
        });
    }

    private void SynchronizeHero()
    {
        var detail = ViewModel.Draft?.Source;
        ratingEditor.Draft = ViewModel.Draft?.AspectScores;
        // Cancel as soon as navigation starts, before another local detail is ready.
        if (ViewModel.IsDetailsLoading) BangumiRelated.Deactivate();
        if (displayedGame != detail?.Id)
        {
            displayedGame = detail?.Id;
            DetailsScroll.ChangeView(null, 0, null, disableAnimation: true);
            SetEditing(false);
        }
        EditDetailsButton.IsEnabled = EditorCard.Visibility != Visibility.Visible && ViewModel.CanEditDetails;
        if (!ReferenceEquals(displayedDetail, detail))
        {
            displayedDetail = detail;
            HeroFallbackCover.SourceKey = detail?.CoverKey;
            _ = RefreshPersonalFactsAsync();
            var work = detail?.Metadata;
            SynchronizeCatalog(detail);
            PersonalNotesText.Text = detail?.Entry.Notes ?? "";
            NotesSection.Visibility = VisibilityFor.Text(PersonalNotesText.Text);
            LastPlayedText.Text = UiText.Get("最近游玩 · ") + LastPlayedNames
                .Display(detail?.Entry.LastPlayedAt, detail?.HasPlayHistory ?? false, DateTimeOffset.Now);
            ArtworkSourceText.Text = string.Join("\n", new[]
            {
                detail?.Relationship,
                detail?.CoverDescription,
                detail?.BackdropDescription
            });
            SourceLinks.ItemsSource = work is null
                ? null
                : CandidateDetailLinks.From(work).Select(l => new DetailSourceLink(l.Title, l.Url)).ToArray();
            var title = detail?.Entry.Name ?? "";
            Breadcrumb.ItemsSource = new[]
            {
                UiText.Get("书架"),
                title.Length > 40 ? MediaFields.Prefix(title, 40) + "…" : title
            };
        }
        SynchronizeGameVideos(detail);
        if (!ViewModel.IsDetailsLoading) SynchronizeBangumi();
        SynchronizeReview();
    }

    private void OnRecognitionState(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)) SynchronizeReview();
    }

    private void SynchronizeReview()
    {
        if (synchronizingReview || !IsLoaded) return;
        synchronizingReview = true;
        try
        {
            Recognition.SelectForGame(ViewModel.Draft?.Source.Id);
            ReviewSection.Visibility = VisibilityFor
                .When(Recognition.SelectedGameId == ViewModel.Draft?.Source.Id && Recognition.HasSelection);
        }
        finally
        {
            synchronizingReview = false;
        }
    }

    private void SetEditing(bool value)
    {
        var changing = (EditorCard.Visibility == Visibility.Visible) != value;
        EditorCard.Visibility = VisibilityFor.When(value);
        ReadOnlyDetails.Visibility = VisibilityFor.When(!value);
        EditDetailsButton.IsEnabled = !value && ViewModel.CanEditDetails;
        // Keep the breadcrumb and commands in place. Editing replaces the reading surface as a whole.
        HeroHost.Visibility = VisibilityFor.When(!value);
        if (!changing || !IsLoaded) return;
        DetailsScroll.ChangeView(null, 0, null, disableAnimation: true);
        InteractionMotion.EnterPage(DetailsColumn, value ? PageMotion.Forward : PageMotion.Back);
    }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        SetEditing(true);
        NameEditor.Focus(FocusState.Programmatic);
    }

    private async void OnSourceLink(object sender, RoutedEventArgs e)
    {
        if (sender is not HyperlinkButton { Tag: string url } || !CandidateDetailLinks.Allowed(url))
            return;
        await shell.RunPageActionAsync(async () =>
        {
            if (!await Windows.System.Launcher.LaunchUriAsync(new Uri(url)))
                ViewModel.ReportUnexpected();
        });
    }

    private async void OnBreadcrumb(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0) await shell.RunPageActionAsync(shell.GoBackAsync);
    }

    private async void OnLaunch(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(shell.Games.ActivateLaunchAsync);

    private async void OnConfirmPosition(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(shell.Games.ConfirmLaunchPositionAsync);

    private void OnCancelLaunch(object sender, RoutedEventArgs e) => Launch.Cancel();

    // 完全清透 hero stage: the window routes policy (effects allowed and visible) and early release here.
    internal void SetStagePolicy(bool effectsAllowed, bool highContrast, MaterialMode mode)
    {
        heroPresentation.ApplyMotionPolicy();
        HeroStage.SetPolicy(effectsAllowed, highContrast, mode);
        browser.SetStagePolicy(effectsAllowed, highContrast, mode);
    }

    internal void ReleaseStageBeforeLeave() => HeroStage.ReleaseBeforeLeave();
    internal Task<object> AuditStageAsync() => HeroStage.AuditLifecycleAsync();

    internal object FramePresentationEvidence => new
    {
        game = ViewModel.Draft?.Source.Id,
        frameOpacity = HeroFrame.Opacity,
        preview = HeroPreview.Visibility == Visibility.Visible && HeroPreview.ActualHeight > 0,
        previewTitle = HeroPreviewTitle.Text,
        finalTitle = HeroTitle.Text,
        hostHeight = HeroHost.ActualHeight,
        frameHeight = HeroFrame.ActualHeight,
        previewOpacity = HeroPreview.Opacity,
        previewTextOpacity = HeroPreviewContent.Opacity,
        previewBorder = HeroPreview.BorderThickness,
        previewLayerHeight = HeroPreview.ActualHeight,
        revealing = heroPresentation.IsRevealing,
        revealCount = heroPresentation.RevealCount,
        catalogPending = heroPresentation.Pending,
        revealQueued = heroPresentation.Queued,
        artwork = HeroStage.CoverKey is not null,
        ready = HeroStage.HasCurrentPresentation,
        effective = HeroStage.Effective,
        stageWidth = HeroStage.ActualWidth,
        stageHeight = HeroStage.ActualHeight,
        safeToShow = !heroPresentation.Pending && (HeroStage.CoverKey is null || HeroStage.HasCurrentPresentation)
    };

    internal object StageEvidence => new
    {
        placement = "Details hero",
        frameOpacity = HeroFrame.Opacity,
        presentationPending = heroPresentation.Pending,
        revealQueued = heroPresentation.Queued,
        catalogDataMilliseconds,
        catalogPrepared = catalog.Entry?.Prepared ?? false,
        catalogMediaPrepared = catalog.Entry?.MediaPrepared ?? false,
        cardImages = RichCatalog.ImageEvidence,
        fallbackCover = new
        {
            visible = HeroFallbackCover.Visibility == Visibility.Visible,
            loaded = HeroFallbackCover.HasImage,
            status = HeroFallbackCover.SourceStatus
        },
        width = HeroStage.ActualWidth,
        height = HeroStage.ActualHeight,
        aspect = HeroStage.ActualHeight > 0 ? HeroStage.ActualWidth / HeroStage.ActualHeight : 0,
        hasCg = HeroStage.CoverKey is not null,
        textScreened = heroArtwork?.TextScreened,
        artworkSourceId = heroArtwork?.SourceWorkId,
        artworkReference = heroArtwork?.ReferenceTitle,
        catalogBrowser = Browsing ? browser.Current : null,
        catalogHero = browser.HeroEvidence,
        tagGroups = browser.ShelfEvidence,
        overlayBounds = HeroOverlayBounds,
        overlay = new
        {
            title = HeroTitle.Text,
            titleWidth = HeroTitle.ActualWidth,
            titleHeight = HeroTitle.ActualHeight,
            titleFontSize = HeroTitle.FontSize,
            titleMaxLines = HeroTitle.MaxLines,
            titleWrapping = HeroTitle.TextWrapping.ToString(),
            zIndex = Canvas.GetZIndex(HeroLayout),
            facts = HeroFacts.Evidence
        },
        actions = HeroActions.Children.OfType<FrameworkElement>().Where(e => e.Visibility == Visibility.Visible)
            .Select(e => new
            {
                name = e.Name,
                width = e.ActualWidth,
                height = e.ActualHeight,
                x = e.TransformToVisual(HeroActions).TransformPoint(new Windows.Foundation.Point()).X,
                y = e.TransformToVisual(HeroActions).TransformPoint(new Windows.Foundation.Point()).Y
            }).ToArray(),
        plateTheme = HeroPlate.RequestedTheme.ToString(),
        plateWidth = HeroPlate.ActualWidth,
        plateHeight = HeroPlate.ActualHeight,
        stage = HeroStage.Evidence
    };

    private void OnDetailsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Reflow the existing controls; drafts, launch state and image ownership stay in place.
        var narrow = e.NewSize.Width < 820;
        var inset = narrow ? 16 : 32;
        TopHeaderBar.Padding = new Thickness(inset, 0, inset, 16);
        SaveBar.Margin = new Thickness(inset, 8, inset, 16);
        DetailsColumn.Padding = narrow ? new Thickness(16, 0, 16, 16) : new Thickness(32, 0, 32, 28);
        TopHeaderBar.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : GridLength.Auto;
        HeroActions.StackTrailing(narrow);
        HeroActions.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        var compactEditor = e.NewSize.Width < 600;
        EditorCard.Padding = compactEditor ? new Thickness(16, 16, 16, 16) : new Thickness(24, 20, 24, 20);
        EditorHeader.ColumnDefinitions[1].Width = compactEditor ? new GridLength(0) : GridLength.Auto;
        EditorHeaderActions.StackTrailing(compactEditor);
        EditorHeaderActions.ColumnDefinitions[0].Width = compactEditor
            ? new GridLength(1, GridUnitType.Star)
            : GridLength.Auto;
        EditorHeader.RowSpacing = compactEditor ? 10 : 0;
        PersonalFields.RowSpacing = compactEditor ? 14 : 0;
        IdentityFields.RowSpacing = narrow ? 14 : 0;
        TagFields.RowSpacing = compactEditor ? 14 : 0;
        IdentityFields.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(2, GridUnitType.Star);
        PersonalFields.StackTrailing(narrow);
        TagFields.ColumnDefinitions[1].Width = compactEditor ? new GridLength(0) : ResponsiveGrid.Star;
        TagsEditor.StackTrailing(compactEditor);
        PersonalFields.ColumnDefinitions[1].Width = compactEditor ? new GridLength(0) : GridLength.Auto;
        FavoriteEditor.StackTrailing(compactEditor);
    }

    private object HeroOverlayBounds => new
    {
        desiredHeight = HeroPlate.DesiredSize.Height,
        elements = new FrameworkElement[]
        {
            HeroTitle,
            HeroFacts,
            HeroStatusText,
            HeroRatingText,
            HeroPlayText,
            LastPlayedText
        }
            .Where(e => e.Visibility == Visibility.Visible && e.ActualHeight > 0).Select(e =>
            {
                var point = e.TransformToVisual(HeroPlate).TransformPoint(new Windows.Foundation.Point());
                return new
                {
                    name = e.Name,
                    x = point.X,
                    y = point.Y,
                    width = e.ActualWidth,
                    height = e.ActualHeight,
                    insidePlate = point.X >= -.5 && point.Y >= -.5 && point.X + e.ActualWidth <= HeroPlate.ActualWidth +
                        .5 && point.Y + e.ActualHeight <= HeroPlate.ActualHeight + .5
                };
            }).ToArray()
    };

    private void OnHeroSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateHeroFrame(e.NewSize.Width);
    }

    private void SetHeroArtwork(BannerChoice? choice)
    {
        if (HeroStage.CoverKey != choice?.Key) heroPresentation.Reset();
        heroArtwork = choice;
        HeroStage.CoverKey = choice?.Key;
        UpdateHeroFrame(HeroFrame.ActualWidth);
    }

    private void OnRetryHeroArtwork(object sender, RoutedEventArgs e)
    {
        if (HeroStage.ImageUnavailable) heroPresentation.Reset();
        HeroStage.RetryFailedImage();
        HeroFallbackCover.RetryFailed();
    }

    private void UpdateArtworkAvailability()
    {
        var failedPoster = HeroFallbackCover.Visibility == Visibility.Visible &&
            HeroFallbackCover.SourceKey is not null &&
            !HeroFallbackCover.HasImage && HeroFallbackCover.SourceStatus is not ("not-started" or
                "loading" or "no-source" or "cancelled");
        HeroArtworkFailure.Visibility = VisibilityFor.When(HeroStage.ImageUnavailable || failedPoster);
    }

    private void UpdateHeroFrame(double width)
    {
        if (width < 1) return;
        var frame = BannerFrameLayout.ArtworkFrame(HeroFrame, HeroStage, heroArtwork);
        var compact = frame.Width < 560;
        var dense = frame.Height is > 0 and < 340;
        HeroFallbackCover.Visibility = VisibilityFor.When(frame.Height <= 0 && HeroFallbackCover.SourceKey is not null);
        HeroPlateContent.ColumnSpacing = HeroFallbackCover.Visibility == Visibility.Visible ? 18 : 0;
        HeroFallbackCover.Width = compact ? 64 : 126;
        HeroFallbackCover.Height = compact ? 86 : 168;
        HeroPreview.MinHeight = HeroFallbackCover.SourceKey is null
            ? 0 : HeroFallbackCover.Height + HeroPlate.Padding.Top + HeroPlate.Padding.Bottom;
        UpdateArtworkAvailability();
        HeroTitleLayout.Fit(HeroTitle, HeroPlate, frame.Width, compact, dense);
        // A poster-only header has room for a separate reading column. Keep the CG plate compact.
        bool sideBySide = frame.Height <= 0 && frame.Width >= 880;
        Grid.SetColumn(HeroPersonalDivider, sideBySide ? 1 : 0);
        Grid.SetRow(HeroPersonalDivider, sideBySide ? 0 : 1);
        HeroPersonalDivider.Margin = sideBySide ? new Thickness(22, 4, 24, 4) : new Thickness(0, 7, 0, 7);
        HeroPersonalDivider.Width = sideBySide ? 1 : double.NaN;
        HeroPersonalDivider.Height = sideBySide ? double.NaN : 1;
        Grid.SetColumn(PersonalSummary, sideBySide ? 2 : 0);
        Grid.SetRow(PersonalSummary, sideBySide ? 0 : 2);
        // Detached posters get a vertical record strip. Keep the CG plate to two short lines.
        const int recordWidth = 296;
        PersonalSummary.Width = sideBySide ? recordWidth : double.NaN;
        PersonalSummary.Spacing = sideBySide ? 12 : 6;
        PersonalFacts.VerticalSpacing = PlayFacts.VerticalSpacing = sideBySide ? 12 : 4;
        PersonalFacts.CardWidth = PlayFacts.CardWidth = sideBySide ? recordWidth : 0;
        StatusGlyph.Visibility = RatingGlyph.Visibility = DurationGlyph.Visibility = HistoryGlyph.Visibility =
            VisibilityFor.When(sideBySide);
        HeroStatusText.FontSize = HeroRatingText.FontSize = compact ? 12 : sideBySide ? 14 : 13;
        HeroFacts.Dense = dense;
        HeroFacts.Compact = compact;
        BannerFrameLayout.Apply(HeroFrame, HeroStage, HeroLayout, HeroPlate, heroArtwork);
    }

    public string StatusLabel(string status) => UiText.Get("当前状态 · ") + StatusNames.Display(status);

    public Visibility HasInstallations(int count) => count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility NoInstallations(int count) => count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public string? LaunchHint(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    // Saved rating only; the editor's in-progress text never reaches the hero.
    public string RatingLabel(double? rating) => rating is null
        ? UiText.Get("未评分")
        : UiText.Get("我的评分") + " · " + UiText.Format($"{rating:0.#} 分");

    public string DirtyText(bool dirty) => dirty ? UiText.Get("有尚未保存的修改") : UiText.Get("当前资料已保存");

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        await ViewModel.SaveAsync();
        if (!ViewModel.IsDirty)
        {
            SetEditing(false);
            EditDetailsButton.Focus(FocusState.Programmatic);
        }
    }

    private async void OnCancel(object sender, RoutedEventArgs e)
    {
        await ViewModel.CancelAndReloadDetailsAsync();
        if (!ViewModel.IsDirty)
        {
            SetEditing(false);
            EditDetailsButton.Focus(FocusState.Programmatic);
        }
    }
}
