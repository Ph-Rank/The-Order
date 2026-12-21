using System.Reflection;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Infrastructure.Online;
using TheOrder.Infrastructure.Recognition;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI.Startup;

// Process-wide resources are opened here, once, in dependency order. Window owns
// the UI, Sessions owns the running engine. Neither is disposed a second time.
internal sealed class Composition(NativeConfiguration config) : IAsyncDisposable
{
    private readonly Stack<Func<ValueTask>> close = new();

    private T Open<T>(T resource) where T : IDisposable
    {
        close.Push(() =>
        {
            resource.Dispose();
            return ValueTask.CompletedTask;
        });
        return resource;
    }

    private T Drain<T>(T resource) where T : IAsyncDisposable
    {
        close.Push(resource.DisposeAsync);
        return resource;
    }

    public async ValueTask DisposeAsync()
    {
        List<Exception>? errors = null;
        while (close.TryPop(out var release))
            try
            {
                await release();
            }
            catch (Exception e)
            {
                (errors ??= []).Add(e);
            }
        if (errors is not null) throw new AggregateException(errors);
    }

    public static async Task<NativeHost> CreateAsync()
    {
        var profile = Program.Profile;
        var diagnostics = Program.Flag("DIAGNOSTICS");
        var config = profile?.Configuration(diagnostics) ?? new NativeConfiguration(Program.Option("DATA_DIR"), diagnostics);
        var scope = new Composition(config);
        try
        {
            return await scope.StartAsync(profile);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    private async Task<NativeHost> StartAsync(NativeProfileStore? profile)
    {
        // Resolve both languages before constructing any localized view or label.
        var (languages, contentLanguages) = await OpenLanguagesAsync();

        var log = profile is null ? null : new NativeLifecycleJournal(profile);
        var scenario = config.Diagnostics ? Open(new SyntheticScenario()) : null;
        var fixture = scenario?.Online;
        var personal = scenario?.Personal;
        var readOnly = Program.TestFlag("READ_ONLY_OAUTH_ACCEPTANCE");

        // Local reads and writes share one opened library and one file identity policy.
        var codec = profile?.LibraryCodec ?? new NativeLibraryCodec();
        var library = Drain(new OfflineLibraryClient(ct => NativeProfileStore.OpenLibraryAsync(codec, config, ct),
            new LegacyClientTextRules()));
        var filesystem = new WindowsFilesystemIdentity();
        var scan = new WindowsScanFilesystem();
        var scanner = new BoundedScanner(filesystem, scan);
        var index = Program.CreateTitleIndex();
        var sources = new LibrarySourcesService(new WindowsLibrarySourcesStore(config), filesystem, scan, scanner,
            new WindowsSteamLibraryScanner(filesystem, scanner, index), library);

        var auth = CreateAuthentication(fixture, personal, readOnly);
        var rate = new NextMoeRateCoordinator();
        var catalogHttp = fixture is not null && personal is not null
            ? fixture.Client
            : Open(OnlineClients.CreateCatalog());
        var transport = new CatalogTransport(fixture?.Client ?? catalogHttp, auth,
            new Uri("https://api.nextmoe.dev/v2/"), rate: fixture is null ? rate : null);
        var catalog = new NextMoeCatalog(transport, clock: fixture is null ? null : () => fixture.Now);
        var policy = new CatalogBrowsePolicy();
        var browse = new CatalogBrowseClient(catalog, policy);
        var (nextMoe, writer) = OpenPersonalSync(library, catalog, catalogHttp, auth, rate, personal, readOnly);

        // Fixed public APIs have a separate pool from arbitrary image URLs and credential-bearing catalog requests.
        var publicHttp = Open(OnlineClients.CreateMedia());
        var personalHttp = personal is null ? publicHttp : catalogHttp;
        var access = new BangumiAccessContext();
        var bangumi = new BangumiAuthorization(new WindowsBangumiCredentialStore(config),
            new BangumiAccountProvider(personalHttp), access,
            new BangumiOAuthProvider(publicHttp, new WindowsBangumiOAuthBrowser(), BangumiOAuthDefaults.Service));
        var vndb = new VndbAuthorization(new WindowsVndbCredentialStore(config), new VndbAccountProvider(personalHttp));

        var artwork = new IsolatedArtworkCache(config);
        var thumbnails = new IsolatedThumbnailCache(config);
        var frames = new IsolatedHeroFrameCache(config);
        var raster = new WindowsRasterCodec();
        var banners = Drain(new IsolatedPersonalBannerStore(config, raster));
        var (images, presentations) = OpenArtwork(publicHttp, scenario,
            artwork, thumbnails, banners, raster, catalog, auth.AuthContext);

        var preferences = new IsolatedUiPreferencesStore(config);
        var workspace = new WorkspaceViewModel(scenario?.Wrap(library) ?? library,
            scenario?.Wrap(preferences) ?? preferences,
            presentations, scenario is null ? null : scenario.DelayBatchInput);
        if (scenario?.HoldPreferences != true) await workspace.PrepareStartupThemeAsync();

        var online = new OnlineViewModel(browse, auth, new OnlineLibraryClient(library, catalog), workspace);
        var decisions = new IsolatedMediaIdentityDecisions(config);
        var catalogViews = CreateCatalogViews(publicHttp, access, browse, presentations,
            images, library, online, decisions);
        var recognition = CreateRecognition(library, workspace, decisions, index, catalog, auth.AuthContext);

        IOfflineFilesClient files = new OfflineFilesClient(library, filesystem, scanner, raster);
        if (scenario is not null) files = scenario.Wrap(files);

        var fileEdits = new FilesViewModel(files, workspace);
        var backups = new WindowsLibraryBackupStore(config, codec);
        var (updates, installer, ib) = OpenUpdates();

        var walkthroughs = new NextMoeWalkthroughs(transport);
        var guides = Drain(new WindowsWalkthroughSessions(library, walkthroughs, config, auth, new GuideDagreLayout(),
            new WindowsLocalReading(filesystem, new TheOrder.Infrastructure.LocalDocumentParser())));
        var launchPolicy = new LaunchPolicy();
        var sessions = CreateSessions(library, filesystem, launchPolicy, guides);

        var settings = new WindowSettings(new(config))
        {
            DataDirectory = config.DataDirectory ?? UiText.Get("未指定；不会访问正式书架"),
            Languages = languages,
            ContentLanguages = contentLanguages,
            NextMoe = nextMoe,
            Updates = updates,
            Material = Drain(new MaterialPreferencesStore(config)),
            Recognition = Drain(new RecognitionPreferencesStore(config)),
            Bangumi = new(bangumi),
            Vndb = new(vndb),
            LaunchDefaults = new(Drain(new GlobalLaunchDefaultsStore(config)), launchPolicy, filesystem),
            Browsing = new(Drain(new CatalogBrowsePreferencesStore(config)), policy),
            Backups = new(new LibraryBackupService(library, backups), workspace)
        };

        await settings.LoadCloseActionAsync();

        // Only the shell owns navigation. Construct each view directly with its own services.
        DetailsPage CreateDetails(MainWindow shell) => new(shell, fileEdits, recognition, frames, catalogViews, banners,
            new OnlineCoverSelectionClient(library, catalog, auth.AuthContext, presentations), nextMoe);
        SettingsPage CreateSettings(MainWindow shell) => new(shell, online, recognition,
            new LibraryMigrationService(library, new WindowsIsolatedMigrationSource(), backups),
            backups,
            new ImageCacheStorage(artwork, thumbnails, frames), guides, library, CreateFeedback);

        var metadataSources = new MetadataSourceClient(library, new DirectMetadataSources(personalHttp, access));
        var bangumiWriter = new BangumiCollectionWriter(personalHttp, access);
        CollectionDialogs CreateCollections(MainWindow shell) => new(shell,
            new CollectionBindingClient(library, catalog, metadataSources),
            new SiteLibraryReadback(bangumi, vndb, new SiteLibraryReader(personalHttp), library.ReadSnapshot),
            () => new(settings.Vndb, settings.Bangumi, nextMoe, bangumiWriter, writer, () => library.CurrentSnapshot));

        var feedback = OpenFeedback();
        FeedbackDialog CreateFeedback(XamlRoot root) => new(root, feedback, new(AppReleaseIdentity.Version,
            Environment.OSVersion.Version.ToString(), (int)Math.Round(root.RasterizationScale * 100)),
            log?.RecentWarnings() ?? "");

        var window = new MainWindow(
            workspace, config, library, settings, sessions,
            fileEdits, new LaunchFileDiscovery(filesystem, scan), sources, new WindowsLocalResources(filesystem),
            recognition, metadataSources, catalogViews, new DiscoveryFeedViewModel(catalog, policy, auth.AuthContext),
            ib, guides,
            CreateDetails, CreateSettings, CreateCollections,
            scenario);
        return new(this, window, sessions, installer, log);
    }

    private (AppUpdateViewModel, WindowsUpdateInstaller, WindowsIllusoryBody) OpenUpdates()
    {
        var packages = new WindowsUpdatePackages(config);
        var installer = new WindowsUpdateInstaller(config, packages);
        var feed = Open(new GitHubUpdateFeed());
        var updates = Open(new AppUpdateViewModel(Program.TestFlag("VISUAL_TEST") && Program.Flag("UPDATE_FIXTURE")
            ? new SyntheticUpdates()
            : feed,
            packages, installer, AppReleaseIdentity.Version, new UpdateChannelPreferencesStore(config)));
        var ib = new WindowsIllusoryBody(feed, Drain(new IllusoryBodyPreferencesStore(config)),
            config.DataDirectory ??
                throw new InvalidOperationException("Illusory Body requires an explicit native profile."));

        return (updates, installer, ib);
    }

    private async Task<(LanguageSettings, ContentLanguageSettings)> OpenLanguagesAsync()
    {
#if NATIVE_MULTILINGUAL_ENABLED
        const bool languageSelection = true;
#else
        const bool languageSelection = false;
#endif
        var languages = Drain(new LanguageSettings(Drain(new LanguagePreferencesStore(config)),
            WindowsUiLanguage.Current(), languageSelection));
        await languages.InitializeAsync();
        var contentLanguages = Drain(new ContentLanguageSettings(Drain(new ContentLanguagePreferencesStore(config))));
        await contentLanguages.InitializeAsync();
        return (languages, contentLanguages);
    }

    private NextMoeAuthentication CreateAuthentication(SyntheticOnline? fixture,
        SyntheticNextMoe? personal, bool readOnly)
    {
        IApiKeyStore keys = fixture is not null && !Program.Flag("ONLINE_REAL_STORE")
            ? fixture
            : new IsolatedCredentialStore(config);
        INextMoeOAuth oauth = personal is null ? new NextMoeOAuth(Open(NextMoeOAuth.CreateClient())) : personal;
        IOAuthLogin browser = personal is null ? new WindowsOAuthLogin(new WindowsOAuthSystemBrowser()) : personal;
        return new(keys, new WindowsNextMoeAuthStore(config), oauth, browser, catalogOnlyLogin: readOnly);
    }

    // A catalog replay need not impersonate a signed-in user. Both real and replayed
    // accounts must honor the read-only acceptance mode, including automatic sync.
    private (NextMoeSettingsViewModel, INextMoeCollectionWriter) OpenPersonalSync(
        OfflineLibraryClient library, NextMoeCatalog catalog,
        HttpClient http, NextMoeAuthentication auth, NextMoeRateCoordinator rate,
        SyntheticNextMoe? personal, bool readOnly)
    {
        INextMoePersonalApi syncApi;
        INextMoeCollectionWriter writer;
        if (personal is null)
        {
            var api = new NextMoePersonalApi(http, auth, rate);
            syncApi = api;
            writer = api;
        }
        else
        {
            syncApi = personal;
            writer = personal;
        }

        if (readOnly)
        {
            syncApi = new ReadOnlyPersonalApi(syncApi);
            writer = new DisabledNextMoeCollectionWriter();
        }

        var sync = new PersonalSyncCoordinator(auth, syncApi, new WindowsPersonalSyncStore(config), library, catalog);
        return (Drain(new NextMoeSettingsViewModel(auth, sync, automaticSyncEnabled: !readOnly)), writer);
    }

    private (ImagePipeline, CatalogPresentationService) OpenArtwork(HttpClient publicHttp,
        SyntheticScenario? scenario,
        IsolatedArtworkCache artwork, IsolatedThumbnailCache thumbnails, IsolatedPersonalBannerStore banners,
        WindowsRasterCodec raster, NextMoeCatalog catalog, OnlineAuthContext access)
    {
        var imageHttp = Program.IsTest && Program.Option("PERFORMANCE_COVERS") is not null
            ? Open(new PerformanceImageFixture()).Client
            : scenario?.Online?.Client;
        var remote = new RemoteCoverSource(imageHttp ?? Open(RemoteCoverSource.CreateClient()),
            artwork, imageHttp is null ? publicHttp : null);
        var combined = new CombinedCoverSources(remote, banners);
        var images = Drain(new ImagePipeline(scenario?.Wrap(combined) ?? combined, raster, thumbnails,
            new ImageOptions(MaximumEdge: ArtworkSizing.MaximumEdge)));
        var publicSources = imageHttp is null
            ? new PublicArtworkSources(
                new VndbArtworkSource(publicHttp, () =>
                    File.OpenRead(Path.Combine(AppContext.BaseDirectory, "data", "vndb-banner-hints.json"))),
                new SteamArtworkSource(publicHttp, images))
            : null;
        var presentations = new CatalogPresentationService(catalog, images, remote,
            new IsolatedCatalogPresentationCache(config),
            () => new WindowsArtworkTextDetector(), access, publicSources);
        return (images, presentations);
    }

    private RecognitionViewModel CreateRecognition(OfflineLibraryClient library,
        WorkspaceViewModel workspace, IMediaIdentityDecisions decisions,
        TitleIndex index, NextMoeCatalog catalog, OnlineAuthContext access)
    {
        var evidence = new WindowsRecognitionEvidence(new LocalEvidenceParser());
        var ranker = new ReleaseAwareRanking();
        var queue = new RecognitionQueue(library,
            new RecognitionEngine(index, evidence, ranker, catalog, access), access);
        var reviews = new RecognitionReviewService(library, queue, new IsolatedRecognitionReviewStorage(config),
            new RecognitionReviewCodec(), evidence, ranker, catalog, access);
        return new(library, queue, reviews, catalog, access, workspace, decisions);
    }

    private AppSessionHost CreateSessions(OfflineLibraryClient library,
        WindowsFilesystemIdentity filesystem, LaunchPolicy launchPolicy, WindowsWalkthroughSessions guides)
    {
        // Deferred until launch defaults are loaded. NativeHost drains this work
        // before disposing the profile and the power-event subscription.
        return new(OpenEngineAsync, () => library.CurrentSnapshot, guides.PrepareForGameAsync);

        async Task<SessionEngine?> OpenEngineAsync()
        {
            await library.LoadAsync(CancellationToken.None).ConfigureAwait(false);
            if (!library.Capability.Loaded) throw new IOException(library.Capability.Message);
            if (!library.Capability.CanEdit) return null;

            return library.CreateSessionEngine(filesystem, new WindowsGameProcesses(filesystem),
                new IsolatedLaunchPositionStore(config), new WindowsSessionClock(),
                new WindowsSessionRecoveryTokens(config), Open(new WindowsSessionPowerEvents()),
                launchPolicy, requireRecordingMinimum: true);
        }
    }

    private GitHubFeedbackClient OpenFeedback()
    {
        var clientId = typeof(Composition).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "GitHubFeedbackClientId")?.Value;
        var feedbackHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(18),
            MaxResponseContentBufferSize = 65536
        };
        return Open(new GitHubFeedbackClient(feedbackHttp, new WindowsFeedbackCredentials(config), clientId));
    }

    private CatalogViews CreateCatalogViews(HttpClient http, BangumiAccessContext access,
        CatalogBrowseClient browse, CatalogPresentationService presentations, ImagePipeline images,
        OfflineLibraryClient library, OnlineViewModel online, IsolatedMediaIdentityDecisions decisions)
    {
        var relations = new BangumiRelationsProvider(http, access: access);
        var subjects = new BangumiSubjectDetailsProvider(http, access: access);
        var books = new IsolatedBookBibliographyStore(config);
        // Historical iTunes links remain user data. MusicBrainz is the only remote outlet source.
        var music = new MusicBrainzProvider(http);
        var media = new RelatedMediaReaders(
            new BangumiSubjectDetailsService(subjects, access: access,
                cache: new IsolatedBangumiSubjectDetailsCache(config)),
            new MusicBrainzService(music, decisions, new IsolatedMusicBrainzCache(decisions)), music,
            new AniListService(new AniListProvider(http), decisions, new IsolatedAniListCache(decisions),
                bookSupplementProvider: new MangaDexBookLinksProvider(http)),
            Drain(new BangumiWatchDataService(new BangumiWatchDataProvider(http),
                Drain(new IsolatedWatchDataSnapshotStore(config)))),
            new BangumiEpisodesService(subjects, access: access),
            new BookBibliographyService(new NdlBibliographyProvider(http), books, books),
            new BangumiBookRelationsService(relations, access));
        var kind = Program.Profile?.Manifest.ProfileKind;
        var video = new IgdbGameVideoProvider(http,
            IgdbServiceEndpoint.Resolve(kind, Program.Option("IGDB_SERVICE_URL")), kind == NativeProfileKind.Test);
        return new(browse, presentations, images, library, online, media,
            new BangumiRelationsService(relations, new IsolatedBangumiRelationsCache(config), access: access),
            relations, access,
            new GameVideoReader(video, new IsolatedGameVideoCache(config)), decisions);
    }
}
