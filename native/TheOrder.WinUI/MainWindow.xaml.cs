using System.Collections.Immutable;
using System.ComponentModel;
using Microsoft.UI.Windowing;
using TheOrder.Presentation;
using TheOrder.Platform.Windows;
using TheOrder.WinUI.Views;
using TheOrder.WinUI.Startup;

namespace TheOrder.WinUI;

public sealed partial class MainWindow : Window
{
    public WorkspaceViewModel ViewModel { get; }
    private readonly OfflineLibraryClient library;
    internal LibrarySnapshot? CurrentLibrary => library.CurrentSnapshot;
    internal CancellationToken Lifetime => windowLifetime.Token;
    internal LibraryPage LibraryView { get; private set; } = null!;
    internal DetailsPage DetailsPage { get; private set; } = null!;
    internal SettingsPage SettingsView { get; private set; } = null!;
    internal StatusPage StatusView { get; }
    private PluginsPage? pluginsPage;
    private readonly WindowsIllusoryBody illusoryBody;

    internal WindowSettings Settings { get; }
    private StatisticsPage statisticsPage = null!;
    private readonly NavigationRail rail;
    private readonly CancellationTokenSource windowLifetime = new();

    internal bool Stopping => windowLifetime.IsCancellationRequested;
    internal Views.OnlinePage OnlineView { get; private set; } = null!;
    private readonly CatalogViews catalog;
    private readonly RecognitionViewModel recognition;

    internal ImportPage ImportView => field ??= new(this, files, recognition);
    internal InstallationsPage InstallationsPage => field ??= new(this, files, resources);
    private readonly FilesViewModel files;

    internal GameLaunchActions Games { get; }
    public AppSessionHost Sessions { get; }
    internal bool CommandsBlocked { get; private set; }
    private Task? initialization;
    private readonly DiagnosticsPanel? testPanel;
    internal FixtureFiles? TestOutput => testPanel?.Probe.TestOutput;

    private readonly WindowsWalkthroughSessions guides;
    private readonly WindowsLocalResources resources;
    internal LibraryFolders Folders { get; }
    internal LibraryDialogs Dialogs { get; }
    internal CollectionDialogs Collections { get; }

    // Start only when the caller's prerequisite is ready. All callbacks are
    // detached on the dispatcher before their window-owned services are drained.
    internal void Schedule(TimeSpan interval, EventHandler<object> tick)
    {
        if (Stopping) return;
        var timer = new DispatcherTimer { Interval = interval };
        timer.Tick += tick;
        windowLifetime.Token.Register(() =>
        {
            timer.Stop();
            timer.Tick -= tick;
        });
        timer.Start();
    }

    internal MainWindow(
        WorkspaceViewModel workspace, NativeConfiguration configuration, OfflineLibraryClient library,
        WindowSettings settings, AppSessionHost sessions,
        FilesViewModel files, LaunchFileDiscovery launchFiles, LibrarySourcesService sources,
        WindowsLocalResources resources,
        RecognitionViewModel recognition, MetadataSourceClient metadataSources, CatalogViews catalogViews,
        DiscoveryFeedViewModel discovery,
        WindowsIllusoryBody illusoryBody, WindowsWalkthroughSessions guides,
        Func<MainWindow, DetailsPage> createDetails, Func<MainWindow, SettingsPage> createSettings,
        Func<MainWindow, CollectionDialogs> createCollections,
        SyntheticScenario? scenario)
    {
        this.illusoryBody = illusoryBody;
        this.guides = guides;
        guides.ChatFormatter = GameChatMarkdown.Format;
        Sessions = sessions;
        Settings = settings;
        Folders = new(this, sources, files);
        this.resources = resources;
        this.library = library;
        Collections = createCollections(this);
        catalog = catalogViews;
        Games = new(this, library, files, launchFiles, illusoryBody, resources);
        this.recognition = recognition;
        this.files = files;
        files.InstallationsCommitted = id => Games.Launch.GameId == id ? Games.Launch.RefreshAsync() : Task.CompletedTask;
        recognition.PrepareImportedArtwork = catalog.Presentations.PrepareAsync;
        catalog.Presentations.Prepared += OnArtworkPrepared;
        ViewModel = workspace;

        InitializeComponent();
        if (configuration.Diagnostics || Program.TestFlag("VISUAL_TEST"))
        {
            testPanel = new(this, catalog, files, recognition, scenario, configuration.Diagnostics);
            Root.Children.Add(testPanel);
        }
        Dialogs = new(this, WorkspaceSurface, library, metadataSources, resources, guides,
            () => catalog.Online.AuthGeneration);
        rail = new(Navigation, RailIndicator);
        StatusView = new(this);
        StatusView.UnreadAttentionChanged += UpdateStatusBadge;
        ApplyTheme();
        Playground = new(this, configuration, PlaygroundNavigation);
        guides.ChatFactory = Playground.GameChatServiceAsync;
        if (configuration.Profile is null) PlaygroundNavigation.Visibility = Visibility.Collapsed;
        else Root.ActualThemeChanged += (_, _) => Playground.FollowTheme(materialPolicy?.HighContrast);
        SetWindowTitle();

        Settings.Bangumi.Access.Changed += OnBangumiAccessChanged;
        Root.Language = UiText.Culture.Name;
        InitializeWindowChrome();
        Navigation.IsEnabled = false;
        UpdateStartupTheme();
        Root.ActualThemeChanged += (_, _) => UpdateStartupTheme();
        Root.Loaded += OnFirstLoad;

        void OnFirstLoad(object sender, RoutedEventArgs args)
        {
            Root.Loaded -= OnFirstLoad;
            if (Stopping) return;
            SizeForDisplay();
            initialization = InitializeAsync(() =>
                CreatePages(configuration.Diagnostics, discovery, createDetails, createSettings));
            if (testPanel?.Performance is { } run) _ = run.RunAsync(initialization);
        }
    }

    internal PlaygroundWorkspace Playground { get; }

    private async void OnHidePlayground(object sender, RoutedEventArgs e) =>
        await Playground.SetVisibleAsync(false);

    private void SetWindowTitle()
    {
        AppTitleBar.Title = Title = AppReleaseIdentity.IsBeta
            ? $"The Order {AppReleaseIdentity.Version} · Beta"
            : "The Order";
#if PLAYGROUND_ISOLATED_CANDIDATE
        AppTitleBar.Title = Title = "The Order · Playground " + (Program.Flag("PLAYGROUND_FIXTURE") ? "离线演示" : "隔离候选");
#endif
        if (Program.TestFlag("READ_ONLY_OAUTH_ACCEPTANCE"))
            AppTitleBar.Title = Title = $"The Order {typeof(App).Assembly.GetName().Version!.ToString(3)} Test · 只读登录验收";
    }

    private void SizeForDisplay()
    {
        var scale = Root.XamlRoot.RasterizationScale;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var width = Math.Min((int)(1160 * scale), (int)(area.Width * .95));
        var height = Math.Min((int)(820 * scale), (int)(area.Height * .95));
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
    }

    private void CreatePages(bool diagnostics, DiscoveryFeedViewModel discovery,
        Func<MainWindow, DetailsPage> createDetails, Func<MainWindow, SettingsPage> createSettings)
    {
        LibraryView = new(this, diagnostics, catalog.Images, testPanel?.Performance?.Minimal == true);
        statisticsPage = new(this, () => CurrentLibrary);
        DetailsPage = createDetails(this);
        OnlineView = new(discovery, catalog);
        OnlineView.NavigationChanged += RefreshBackNavigation;

        recognition.ReviewCompleted = async (completed, next) =>
        {
            if (ViewModel.Page == WorkspacePage.Details && ViewModel.SelectedId == completed)
                await Navigate(next is null ? WorkspacePage.Library : WorkspacePage.Details, next);
        };
        recognition.PropertyChanged += OnRecognitionState;
        SettingsView = createSettings(this);
        ViewModel.CollectionEdited += edits => _ = Collections.WriteCollectionEditsAsync(edits, requested: false);
        BindAccountEvents();
        StatusView.ObserveWorkspace(files, statisticsPage.ViewModel, catalog.Online);
        files.RecognizeImported = recognition.StartImportedAsync;

        InitializeVisualSystem();
        ViewModel.PropertyChanged += OnState;
        ShowPage();
        InitializeShellInput(diagnostics);
        Schedule(TimeSpan.FromMilliseconds(250), OnLaunchRefresh);
        testPanel?.Start();
    }

    private void BindAccountEvents()
    {
        Settings.NextMoe.Access.Changed += OnNextMoeAccessChanged;
        Settings.NextMoe.IdentityChanged = async () =>
        {
            await catalog.Online.CheckCredentialAsync();
            OnCredentialSaved();
        };

        Schedule(TimeSpan.FromSeconds(30), async (_, _) =>
        {
            if (startupReady && Sessions.Ready && !Sessions.Closing && !CommandsBlocked &&
                ViewModel.CanEdit && !Collections.Writing)
                await Settings.NextMoe.AutomaticAsync();
        });
        Schedule(TimeSpan.FromMinutes(1), async (_, _) =>
        {
            if (startupReady && !CommandsBlocked && !Sessions.Closing)
                await Settings.Bangumi.RefreshIfDueAsync();
        });
        Settings.Browsing.Policy.Changed += OnBrowsingChanged;
    }

    private async void OnAutomaticUpdate(object? sender, object e)
    {
        if (Stopping) return;
        if (sender is DispatcherTimer timer) timer.Interval = TimeSpan.FromHours(12);
        await Settings.Updates.CheckAutomaticallyAsync();
    }

    private async Task InitializeAsync(Action initializePages)
    {
        try
        {
            await startup.PrepareAsync(
                () => PrepareWorkspaceAsync(initializePages),
                () => LibraryView.WaitForInitialArtworkAsync(),
                NextStartupFrameAsync);
            if (testPanel?.Probe.StartupFrameCapture is { } capture) await capture;
            RevealStartupHome();
            if (!CommandsBlocked && !Sessions.Closing)
            {
                if (Program.Profile?.Manifest.ProfileKind == NativeProfileKind.Production)
                    Schedule(TimeSpan.FromSeconds(15), OnAutomaticUpdate);
                LibraryView.FocusResults();
            }
            // Local access is already restored. Network account checks belong to the background lifetime.
            backgroundInitialization = Task.WhenAll(InitializeBackgroundAsync(),
                CommandsBlocked || Sessions.Closing ? Task.CompletedTask : Settings.Bangumi.VerifyStoredOAuthAsync());
            if (!Stopping && Program.TestFlag("PLAYGROUND_OPEN"))
                await Navigate(WorkspacePage.Playground);
        }
        catch (Exception exception)
        {
            ShowStartupFailure(exception);
        }
        RefreshSession();
        startupFinished.TrySetResult(startupReady);
    }

    private async Task PrepareWorkspaceAsync(Action initializePages)
    {
        // Warm the frequently used views while the library opens off-thread.
        // Keep session recovery behind its launch policy and observe it even if XAML fails.
        await Settings.LaunchDefaults.InitializeAsync();
        var opening = Program.TestFlag("STARTUP_EXIT_TEST")
            ? Task.FromException(
                new InvalidOperationException("Synthetic startup failure before library initialization"))
            : Sessions.InitializeAsync();
        try
        {
            initializePages();
        }
        finally
        {
            await opening;
        }

        await guides.InitializeAsync();
        await ViewModel.InitializeAsync();
        await Playground.LoadVisibilityAsync();
        if (!Sessions.Ready || !ViewModel.IsLoaded || ViewModel.Notice.Outcome == ClientOutcome.LoadFailure)
            throw new IOException("Startup library unavailable");

        await LoadMaterialPreferencesAsync();
        await Settings.LoadRecognitionAsync(recognition, ShowLifecycleError);
        await Settings.Browsing.InitializeAsync();
        await Settings.LoadServicesAsync(catalog.Online);
        StatusView.RefreshCatalogStatus(catalog.Online);
        StatusView.RefreshLibraryAccessStatus();
    }

    private void ShowStartupFailure(Exception exception)
    {
        StartupHasFailed = true;
        App.TraceVisualFailure(exception);
        ViewModel.ReportUnexpected();
        StartupRing.IsActive = false;
        StopStartupLogoLighting();
        StopStartupHomeFade();
        WorkspaceSurface.Opacity = 0;
        Navigation.IsHitTestVisible = false;
        RailIndicator.Visibility = Visibility.Collapsed;
        StartupSurface.IsHitTestVisible = true;
        StartupSurface.Visibility = Visibility.Visible;
        StartupRing.Visibility = Visibility.Collapsed;
        StartupError.Text = "程序未能完成启动，原资料已保留。请退出后重试。";
        StartupError.Visibility = StartupExit.Visibility = Visibility.Visible;
        if (Program.TestFlag("STARTUP_EXIT_TEST"))
            DispatcherQueue.TryEnqueue(async () =>
            {
                await Task.Delay(100);
                if (App.Instance is { } app) await app.RequestExitAsync();
            });
    }

    internal FrameworkElement DialogOwner => Root;
    internal ContentDialog? ActiveDialog => DialogLayer.Children.Count == 0
        ? null
        : DialogLayer.Children[0] as ContentDialog;
    public void SetCommandsBlocked(bool value)
    {
        CommandsBlocked = value;
        AppTitleBar.IsBackButtonEnabled = AppTitleBar.IsBackButtonVisible && !value;
        Settings.NextMoe.PauseCommands(value);
        if (value)
        {
            if (ActiveDialog is FeedbackDialog feedback)
                feedback.CancelForExit();
            else ActiveDialog?.Hide();
            Dialogs.Panel.Cancel();
            SettingsView?.CancelTransfer();
        }
        PageContent.IsEnabled = !value;
        RefreshSession();
    }

    public void ShowLifecycleError(string message) => StatusView.Post(new("程序运行", message, InfoBarSeverity.Error));

    public void CancelBackgroundRequests()
    {
        Playground.Cancel();
        CancelOnlineRequests();
        recognition.CancelAll();
        files.CancelScan();
        ViewModel.CancelPendingOperation();
        Settings.NextMoe.Cancel();
        Settings.Bangumi.Cancel();
        Collections.Cancel();
    }

    public Task DrainPersonalRequestsAsync() => Task.WhenAll(Settings.DrainAsync(), Collections.DrainAsync(),
        Dialogs.DrainAsync());

    private async Task ResumeRecognitionAsync(bool retryPending)
    {
        try
        {
            await recognition.StartUnidentifiedAsync(retryPending);
        }
        catch (OperationCanceledException) { }
        catch
        {
            ViewModel.ReportUnexpected();
        }
    }

    private void RefreshSession()
    {
        Navigation.IsEnabled = startupReady && Sessions.Ready && !Sessions.Closing && !CommandsBlocked;
        StatusView.RefreshSessionStatus(backgroundAudio.Failure);
        ApplyMaterialPolicy(force: false);
        App.Instance?.RefreshTray(SessionPresentation.From(Sessions.Session, Sessions.Library,
            Sessions.CanMutate && !CommandsBlocked));
    }

    private void OnState(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.CanEdit))
            Settings.Backups.RefreshAvailability();
        if (e.PropertyName == nameof(WorkspaceViewModel.Items) && ViewModel.Page == WorkspacePage.Statistics
            && statisticsPage?.IsLoaded == true)
            _ = statisticsPage.RefreshAsync();
        if (e.PropertyName == nameof(WorkspaceViewModel.FolderName)) RefreshBackNavigation();
        if (e.PropertyName == nameof(WorkspaceViewModel.Page)) ShowPage();
        if (e.PropertyName == nameof(WorkspaceViewModel.Notice)) StatusView.ReportWorkspaceNotice();
        if (e.PropertyName == nameof(WorkspaceViewModel.CapabilityMessage))
            StatusView.RefreshLibraryAccessStatus();
        if (e.PropertyName == nameof(WorkspaceViewModel.Theme)) ApplyTheme();
    }

    private void OnArtworkPrepared(string id) => DispatcherQueue.TryEnqueue(() =>
    {
        if (catalog.Presentations.PreparedWork(id) is { } work)
            ViewModel.RefreshPreparedCover(id, ImageAddress.Remote(work.CoverUrl, work.FetchedAt));
        DetailsPage.RefreshPrepared(id);
        OnlineView.RefreshPrepared(id);
    });

    private void OnRecognitionState(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            LibraryView.ShowPendingReviews(recognition.Reviews.Length);
            StatusView.RefreshRecognitionStatus(recognition);
        }
        else if (e.PropertyName is nameof(RecognitionViewModel.UseOnline) or nameof(RecognitionViewModel.IncludePe))
            Settings.SaveRecognition(recognition, ShowLifecycleError);
    }

    internal void OnCredentialSaved()
    {
        StatusView.RefreshCatalogStatus(catalog.Online);
        if (catalog.Online.CanAccessCatalog && recognition.UseOnline)
            _ = ResumeRecognitionAsync(retryPending: true);
    }

    // Only at a UI event boundary. Domain and store operations still return their
    // original errors to the caller that owns rollback, retry or cancellation.
    internal async Task RunPageActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception)
        {
            ViewModel.ReportUnexpected();
        }
    }

    internal async Task RecognizeSelectionAsync(ImmutableArray<string> ids)
    {
        if (ids.IsEmpty || !await ResolveUnsavedAsync()) return;
        await recognition.StartAsync(ids, RecognitionMode.Reidentify);
        await Navigate(WorkspacePage.Details, ids[0]);
    }

    internal async Task OpenPendingReviewAsync()
    {
        recognition.RefreshIfDirty();
        if (recognition.Reviews.FirstOrDefault() is { } first)
            await Navigate(WorkspacePage.Details, first.GameId);
    }

    internal async Task RemoveFromLibraryAsync(ImmutableArray<string> ids)
    {
        if (ids.IsDefaultOrEmpty || !await ResolveUnsavedAsync()) return;
        var dialog = Root.Confirmation($"从书架移除 {ids.Length} 部作品？",
            "将移除所选作品的书架条目、个人编辑、安装和游玩记录。不会删除游戏文件。此操作不可撤销。", "从书架移除");
        if (await dialog.ShowInShellAsync() != ContentDialogResult.Primary) return;
        var result = await ViewModel.ApplyLibraryChangeAsync(token => library.RemoveEntriesAsync(ids, token));
        if (result.IsCommitted)
        {
            await recognition.ForgetRemovedAsync(ids);
            if (ViewModel.SelectedId is { } selected && ids.Contains(selected))
                await Navigate(WorkspacePage.Library);
        }
    }

    internal async Task<string?> PickFolder() => (await new Microsoft.Windows.Storage.Pickers.FolderPicker(AppWindow.Id)
    {
        CommitButtonText = UiText.Get("选择此文件夹")
    }.PickSingleFolderAsync())?.Path;

    internal Task<string?> PickFile(params string[] extensions) => PickFileInFolder(null, extensions);

    internal async Task<string?> PickFileInFolder(string? folder, params string[] extensions)
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id);
        if (folder is not null) picker.SuggestedFolder = folder;
        foreach (var extension in extensions) picker.FileTypeFilter.Add(extension);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private void ApplyTheme()
    {
        Root.RequestedTheme = ViewModel.Theme switch
        {
            NativeTheme.Light => ElementTheme.Light,
            NativeTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        ApplyMaterialPolicy();
    }

    public void CancelOnlineRequests()
    {
        catalog.Online.Leave();
        OnlineView?.Cancel();
        DetailsPage?.CancelCatalog();
    }

    private void OnBrowsingChanged()
    {
        catalog.Online.ResetBrowsing();
        OnlineView.ResetBrowsing();
        DetailsPage.ResetBrowsing();
    }

    private void OnLaunchRefresh(object? sender, object e)
    {
        Games.Launch.Refresh();
        RefreshSession();
        Games.RefreshTrackingStatus();
        guides.SetAppearance(Root.ActualTheme == ElementTheme.Light,
            (int)Math.Round((Root.XamlRoot?.RasterizationScale ?? 1) * 96));
        guides.Tick(Games.Launch.Runtime);
        Dialogs.RefreshGuideStatus();
        RefreshBackgroundAudio();
        recognition.RefreshIfDirty();
        if (startupReady && Sessions.Ready && !Sessions.Closing && !CommandsBlocked)
            _ = ViewModel.SynchronizeSessionLibraryAsync(Sessions.Library);
    }

    private void OnNextMoeAccessChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (Stopping || Sessions.Closing) return;
        catalog.Online.RefreshAccessState();
        Settings.NextMoe.RefreshAccessState();
        OnlineView.InvalidateDiscoveryIfStale();
    });

    private void OnBangumiAccessChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (Stopping) return;
        Settings.Bangumi.RefreshState();
        DetailsPage?.InvalidateBangumiAccess();
        OnlineView?.InvalidateBangumiAccess();
    });

    private Task? shutdown;

    // A second close request joins the entire drain, including admitted preference
    // writes and the exit backup. Publish the task before cancellation can re-enter.
    internal Task StopAsync() => shutdown ?? ViewCommand.Track(ref shutdown!, DrainAsync);

    private async Task DrainAsync()
    {
        windowLifetime.Cancel();
        startupFinished.TrySetResult(false);
        Dialogs.Panel.Cancel();
        ActiveDialog?.Hide();
        await audioOperation;
        await backgroundAudio.DisposeAsync();
        // Startup may still be opening a source or merging pending preference overrides.
        if (initialization is not null) await initialization;
        await backgroundInitialization;
        statisticsPage?.Dispose();
        await Task.WhenAll(Dialogs.DrainAsync(), Folders.Pending, Games.PendingHandoff);
        await Folders.DisposeAsync();

        await Playground.DisposeAsync();
        if (SettingsView is not null)
        {
            SettingsView.CancelTransfer();
            await SettingsView.Migration.DisposeAsync();
        }
        Settings.NextMoe.Access.Changed -= OnNextMoeAccessChanged;
        Settings.Bangumi.Access.Changed -= OnBangumiAccessChanged;
        Settings.Bangumi.Dispose();
        DetailsPage?.DisposeBangumi();
        OnlineView?.DisposeRelated();
        CancelOnlineRequests();
        await materialWrite;
        DisposeVisualSystem();
        DisposeShellInput();
        testPanel?.Scenario?.Online?.ReleaseCandidate();
        await Games.Launch.DisposeAsync();
        Games.Installations.Invalidate();
        ViewModel.PropertyChanged -= OnState;
        recognition.PropertyChanged -= OnRecognitionState;
        catalog.Presentations.Prepared -= OnArtworkPrepared;
        await Settings.RecognitionWrite;
        Settings.Browsing.Policy.Changed -= OnBrowsingChanged;
        await Settings.Browsing.DisposeAsync();
        await Settings.LaunchDefaults.DisposeAsync();
        await recognition.DisposeAsync();
        await catalog.Presentations.DisposeAsync();
        await catalog.Online.DisposeAsync();
        await files.DisposeAsync();
        await Settings.Backups.DrainAsync();
        await Settings.Backups.AutomaticAsync(onExit: true);
        await Settings.Backups.DisposeAsync();
        await ViewModel.DisposeAsync();
        windowLifetime.Dispose();
    }
}
