using System.Diagnostics;
using System.Text.Json;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;
using TheOrder.WinUI.Startup;

namespace TheOrder.WinUI;

// Created only for an explicit diagnostic or visual Test. No Test controls or
// polling timers participate in the normal window's visual tree or lifetime.
public sealed partial class DiagnosticsPanel : UserControl
{
    private readonly MainWindow shell;
    private readonly CatalogViews catalog;
    private readonly FilesViewModel files;
    private readonly RecognitionViewModel recognition;
    internal MainWindow.WindowProbe Probe { get; }
    internal SyntheticScenario? Scenario { get; }
    internal PerformanceRun? Performance { get; }
    internal bool Enabled { get; }
    internal bool Polling { get; }
    internal string Runtime => RuntimeState.Text;

    internal DiagnosticsPanel(MainWindow shell, CatalogViews catalog, FilesViewModel files,
        RecognitionViewModel recognition, SyntheticScenario? scenario, bool enabled)
    {
        this.shell = shell;
        this.catalog = catalog;
        this.files = files;
        this.recognition = recognition;
        Probe = new(shell, this);
        Scenario = scenario;
        Enabled = enabled;
        Polling = enabled && !Program.TestFlag("PLAYGROUND_CLEAN");
        if (enabled && Program.PerformanceOutput is not null)
            Performance = new(shell, catalog, Program.Option("PERFORMANCE_DIAGNOSTICS"));
        InitializeComponent();
        Visibility = Visibility.Collapsed;
        Grid.SetRow(this, 2);
    }

    internal void Start()
    {
        if (!Polling) return;
        Visibility = Visibility.Visible;
        if (Scenario?.Online?.BoundaryFixture == true)
            RecognitionBoundaryControls.Visibility = Visibility.Visible;
        if (Performance?.Minimal == true)
            RuntimeState.Text = "THE_ORDER_RUNTIME minimal performance diagnostics (streamed externally)";
        else
            shell.Schedule(TimeSpan.FromMilliseconds(250), (_, _) => Refresh());
    }

    private void OnDelayDetails(object sender, RoutedEventArgs e) => Scenario?.DelayDetails();

    private void OnDelayCandidate(object sender, RoutedEventArgs e) => Scenario?.Online?.DelayCandidate();

    private void OnReleaseCandidate(object sender, RoutedEventArgs e) => Scenario?.Online?.ReleaseCandidate();

    private async void OnSyntheticAuthChange(object sender, RoutedEventArgs e)
    {
        if (Scenario?.Online?.BoundaryFixture == true)
            await catalog.Online.SaveCredentialAsync("synthetic-only-replacement");
    }

    private void OnFailRefresh(object sender, RoutedEventArgs e) => Scenario?.FailNextCommittedRefresh();

    private void OnDelayBatch(object sender, RoutedEventArgs e) => Scenario?.DelayBatch();
    private void OnDelayQuery(object sender, RoutedEventArgs e) => Scenario?.DelayQuery();
    private void OnDelayScan(object sender, RoutedEventArgs e) => Scenario?.DelayScan();
    private void OnFailReload(object sender, RoutedEventArgs e) => Scenario?.FailNextReload();
    private void OnRelease(object sender, RoutedEventArgs e) => Scenario?.Release();

    private void OnCancelOperation(object sender, RoutedEventArgs e) => shell.ViewModel.CancelPendingOperation();

    internal void Refresh()
    {
        if (Performance?.Minimal == true) return;
        Performance?.RecordTick();
        using var process = Process.GetCurrentProcess();
        var snapshot = new
        {
            schema = 1,
            timestamp = DateTimeOffset.UtcNow,
            processId = Environment.ProcessId,
            visual = Probe.VisualEvidence(),
            launch = LaunchEvidence(),
            build = typeof(App).Assembly.ManifestModule.ModuleVersionId.ToString(),
            session = SessionEvidence(),
            lifecycle = new
            {
                ready = shell.Sessions.Ready,
                closing = shell.Sessions.Closing,
                activations = Program.Activations,
                tray = App.Instance?.TrayAvailable,
                hidden = App.Instance?.WindowHidden
            },
            checkpoint = typeof(App).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion,
            itemCount = shell.ViewModel.Items.Count,
            totalCount = shell.ViewModel.TotalCount,
            viewMode = shell.ViewModel.Layout,
            theme = shell.DialogOwner.ActualTheme.ToString(),
            readOnly = shell.ViewModel.IsReadOnly,
            state = WorkspaceState(),
            page = Probe.CurrentScreen,
            viewport = shell.LibraryView.RuntimeViewport(),

            workingSetBytes = process.WorkingSet64,
            privateBytes = process.PrivateMemorySize64,
            processCpuMs = process.TotalProcessorTime.TotalMilliseconds,
            processHandles = process.HandleCount,

            dirty = shell.ViewModel.IsDirty,
            saving = shell.ViewModel.IsSaving,
            detailsLoading = shell.ViewModel.IsDetailsLoading,
            preferenceState = shell.ViewModel.PreferenceState.ToString(),
            savedFilterCount = shell.ViewModel.SavedFilters.Count,
            notice = shell.ViewModel.Notice.Message,
            persistence = shell.ViewModel.PersistenceResult?.Outcome.ToString(),
            refresh = shell.ViewModel.LastRefresh.ToString(),
            scenario = Scenario?.Status ?? "disabled",

            importStage = files.Stage.ToString(),
            candidateCount = files.Candidates.Count,
            scanRoot = files.ScanRoot,
            scanDirectories = files.Progress?.Directories ?? 0,
            scanEntries = files.Progress?.Entries ?? 0,
            duplicateCandidates = files.Candidates.Count(c => c.Preflight.Duplicate is not null),
            installationCount = files.Installations?.Rows.Length ?? 0,
            missingInstallations = files.Installations?.Rows
                .Count(r => r.Status is PreflightStatus.NotFound or PreflightStatus.BrokenLink) ?? 0,
            installationDraft = files.Draft is not null,
            imageMetrics = catalog.Images.Metrics,
            localCoverCount = shell.ViewModel.Items.Count(i => i.HasLocalCover),

            onlineState = catalog.Online.SearchState.ToString(),
            onlineCount = catalog.Online.Items.Count,
            onlineDetails = shell.OnlineView.DetailState.ToString(),
            onlineWorkId = catalog.Online.Discovery.Entry?.Work.Id,
            onlineHasCover = catalog.Online.DetailCoverKey is not null,
            onlineConnection = catalog.Online.ConnectionState.ToString(),
            onlineAuthGeneration = catalog.Online.AuthGeneration,
            onlineCredentialPresent = catalog.Online.HasCredential,
            syntheticDetailRequests = Scenario?.Online?.DetailRequests,
            catalogBrowsing = new
            {
                showNsfw = shell.Settings.Browsing.ShowNsfw,
                generation = shell.Settings.Browsing.Policy.Capture().Generation,
                canChange = shell.Settings.Browsing.CanChange,
                message = shell.Settings.Browsing.Message
            },
            globalLaunch = new
            {
                saved = shell.Settings.LaunchDefaults.Saved,
                canChange = shell.Settings.LaunchDefaults.CanChange,
                hasChanges = shell.Settings.LaunchDefaults.HasChanges,
                message = shell.Settings.LaunchDefaults.Message
            },
            contentLanguage = new
            {
                preferred = ContentLanguage.Preferred,
                fallback = ContentLanguage.Current.Fallback,
                canChange = shell.Settings.ContentLanguages.CanChange
            },
            language = new
            {
                effective = UiText.Language,
                selected = shell.Settings.Languages.Selected,
                system = shell.Settings.Languages.SystemLanguage,
                canChange = shell.Settings.Languages.CanChange,
                restartRequired = UiText.Resolve(shell.Settings.Languages.Selected,
                    shell.Settings.Languages.SystemLanguage) != UiText.Language
            },
            onlineQueryHash = Sha256Hex.Utf8(catalog.Online.Query.Trim()),
            recognition = RecognitionEvidence()
        };
        RuntimeState.Text = "THE_ORDER_RUNTIME " + JsonSerializer.Serialize(snapshot);
    }

    private string WorkspaceState()
    {
        if (shell.ViewModel.IsLoading) return "loading";
        if (!shell.ViewModel.IsLoaded) return "error";
        if (shell.ViewModel.IsReadOnly) return "read-only";
        if (shell.ViewModel.IsSearching) return "searching";
        if (shell.ViewModel.TotalCount == 0) return "empty";
        return shell.ViewModel.Items.Count == 0 ? "zero-results" : "normal";
    }

    private object LaunchEvidence()
    {
        var runtime = shell.Games.Launch.Runtime;
        return new
        {
            outcome = runtime.Outcome.ToString(),
            tracking = runtime.Tracking.ToString(),
            game = runtime.Snapshot?.Game.GameId,
            operation = runtime.Snapshot?.OperationId,
            generation = runtime.Snapshot?.Generation,
            initialPid = runtime.Initial?.Pid,
            currentPid = runtime.Current?.Pid,
            creationTime = runtime.Current?.CreationFileTime
                .ToString(System.Globalization.CultureInfo.InvariantCulture),
            created = runtime.ProcessCreated,
            startMs = runtime.StartMilliseconds,
            attachMs = runtime.AttachMilliseconds,
            handoffMs = runtime.HandoffMilliseconds,
            exitOccurredAtUtc = runtime.ExitOccurredAtUtc,
            lastRequest = shell.Games.Launch.LastRequestOutcome?.ToString(),
            selected = shell.Games.Launch.SelectedInstallationId,
            availability = shell.Games.Launch.Availability.ToString()
        };
    }

    private object SessionEvidence()
    {
        var current = shell.Sessions.Session;
        var session = current?.Session;
        var game = shell.Sessions.Library?.Find(session?.Native?.GameId);
        return new
        {
            id = session?.Id,
            lifecycle = session?.Native?.Lifecycle.ToString(),
            paused = session?.Native?.UserPaused,
            installation = session?.Native?.InstallationId,
            recoveryCount = session?.Native?.Recovery.Count,
            seconds = session?.Seconds,
            tracking = current?.Tracking.ToString(),
            timing = current?.Timing.ToString(),
            error = shell.Sessions.Error,
            pid = current?.Current?.Pid,
            creationTime = current?.Current?.CreationFileTime
                .ToString(System.Globalization.CultureInfo.InvariantCulture),
            accumulated100ns = session?.Native?.Accumulated100ns
                .ToString(System.Globalization.CultureInfo.InvariantCulture),
            count = game?.PlayCount,
            totalSeconds = game?.TotalPlaySeconds
        };
    }

    private object RecognitionEvidence()
    {
        return new
        {
            progress = recognition.Progress,
            reviewCount = recognition.Reviews.Length,
            selectedGame = recognition.SelectedGameId,
            selectedReview = recognition.SelectedId,
            status = recognition.SelectedReview?.Status.ToString(),
            candidateCount = recognition.Candidates.Count,
            candidates = recognition.SelectedReview?.Result?.Candidates.Select(c => new
            {
                id = c.Work.Id,
                high = c.HighConfidence,
                veto = c.Vetoed,
                uncertain = c.VersionNeedsConfirmation,
                score = c.Confidence
            }),
            selectedCandidate = recognition.SelectedCandidateId,
            canApply = recognition.CanApply,
            displayedCandidate = recognition.DisplayedCandidateId,
            remoteFacts = recognition.RemoteFacts,
            hasRemoteCover = recognition.RemoteCoverKey is not null,
            localCandidates = recognition.SelectedReview?.Result?.Identity.LocalCandidates.Length,
            unavailable = recognition.SelectedReview?.Result?.EnrichmentUnavailable,
            algorithm = recognition.SelectedReview?.AlgorithmVersion,
            decision = recognition.LastDecision?.Outcome.ToString(),
            lastJob = recognition.LastJobState?.ToString(),
            online = recognition.UseOnline,
            persistenceError = recognition.PersistenceError
        };
    }
}
