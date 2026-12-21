using System.Collections.Immutable;
using System.ComponentModel;

namespace TheOrder.Presentation;

public enum WorkspacePage
{
    Library,
    Details,
    Settings,
    Import,
    Installations,
    Online,
    Recognition,
    Statistics,
    Playground,
    Status,
    Plugins
}

public enum UnsavedChoice { Stay, Save, Discard }

public enum PreferenceInitialization { Uninitialized, Loading, Ready, LoadFailed }

public enum RefreshOutcome { None, Success, Failed, Superseded }

// No JSON, file paths used for access, network, native API or repository implementation here.
// Await continuations return to the caller's UI context; Application owns background work.
public sealed partial class WorkspaceViewModel(IOfflineLibraryClient client, IUiPreferencesStore preferencesStore,
    ICachedCoverRecommendationSource? cachedCovers = null, Action? beforeBatchParse = null) : ObservableState,
    IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;
    private bool scanning;

    // Only the open phase blocks new queries. During the first projection a new
    // filter can already supersede the startup query, even though IsLoading is true.
    private enum ReloadPhase { Idle, Opening, Projecting }

    private ReloadPhase reload;
    private readonly PageRequest search = new();
    private readonly ShelfProjection shelf = new(cachedCovers);
    private long publishedSearchGeneration;
    private LibrarySnapshot? displayedSessionLibrary;
    private Task sessionLibraryRefresh = Task.CompletedTask;

    public LibraryQuery Query { get; private set; } = new();
    private Guid? requestedFolder;
    private bool gamesOnly;
    public ShelfFolder? CurrentFolder => shelf.Result.CurrentFolder;
    public string? FolderName => CurrentFolder?.Name;
    public bool HasSubfolders => shelf.Result.HasSubfolders;
    public ImmutableArray<ShelfFolder> VisibleFolders => shelf.Result.VisibleFolders;
    public LibrarySnapshot? DisplayedShelf => displayedSessionLibrary;
    public IReadOnlyList<ShelfItem> Rows => shelf.Rows;
    public IReadOnlyList<GameSummary> Items => shelf.Items;
    public GameSummary? ContinuePlaying => shelf.ContinuePlaying;
    public IReadOnlyList<string> Categories => shelf.Result.Categories;
    public IReadOnlyList<string> Tags => shelf.Result.Tags;
    public ImmutableDictionary<string, int> StatusCounts => shelf.Result.StatusCounts;
    public int TotalCount => shelf.Result.Total;
    public double LastQueryMilliseconds { get; private set; }
    public long SelectionVersion { get; private set; }

    private readonly PageRequest detail = new();
    private long draftRevision;

    public WorkspacePage Page { get; private set; }
    public WorkspacePage Section { get; private set; } = WorkspacePage.Library;
    public string? SelectedId { get; private set; }
    public PersonalDraft? Draft { get; private set; }
    public bool IsDirty => Draft?.IsDirty == true;
    public bool IsDetailsLoading => detail.Pending;
    public bool IsLoading => reload != ReloadPhase.Idle;
    public bool IsSearching => search.Pending;
    public bool CanReload => !IsLoading && !IsSaving && !scanning && !disposed;
    public bool CanEdit => client.Capability.CanEdit && CanReload;
    public bool CanEditDetails => CanEdit && Draft is not null;
    public bool CanSave => CanEdit && IsDirty;
    public bool IsLoaded => client.Capability.Loaded;
    public bool IsReadOnly => IsLoaded && !client.Capability.CanEdit;
    public string CapabilityMessage => client.Capability.Message;
    public ClientResult Notice { get; private set; } = new(ClientOutcome.Success, "");

    public bool IsEmpty => IsLoaded && !IsLoading && !IsSearching && publishedSearchGeneration != 0
        && publishedSearchGeneration == search.Version && Rows.Count == 0 && VisibleFolders.IsEmpty;

    public string EmptyText => TotalCount == 0
        ? FolderName == null ? UiText.Get("书架还没有作品") : UiText.Get("此文件夹为空")
        : UiText.Get("没有符合当前条件的作品");

    public string CountText
    {
        get
        {
            if (!IsLoaded) return UiText.Get("尚未加载书架");
            if (publishedSearchGeneration == 0) return UiText.Get("尚无书架查询结果");
            if (!IsLoading && !IsSearching && publishedSearchGeneration != search.Version)
                return UiText.Format($"上次结果 {Rows.Count:N0} / {TotalCount:N0} 部作品");
            if (!VisibleFolders.IsEmpty) return CurrentFolder == null
                ? UiText.Format($"{VisibleFolders.Length:N0} 个文件夹 · 首页 {Rows.Count:N0} 部")
                : UiText.Format($"{VisibleFolders.Length:N0} 个文件夹 · {Rows.Count:N0} 部作品");
            return UiText.Format($"{Rows.Count:N0} / {TotalCount:N0} 部作品");
        }
    }

    internal void SetScanning(bool value)
    {
        if (scanning == value) return;
        scanning = value;
        StateChanged();
    }

    private static readonly PropertyChangedEventArgs[] EditProperties = NotificationGroup(
        nameof(CanEdit), nameof(CanEditDetails), nameof(CanSave), nameof(CanReload));
    private static readonly PropertyChangedEventArgs[] LoadProperties = NotificationGroup(
        nameof(IsLoading), nameof(CanManageFilters), nameof(IsReadOnly), nameof(IsLoaded),
        nameof(CapabilityMessage), nameof(IsEmpty), nameof(EmptyText), nameof(CountText));

    private void StateChanged() => NotifyGroup(EditProperties);

    private ClientResult Report(ClientResult result)
    {
        Notice = result;
        Changed(nameof(Notice));
        return result;
    }

    public void ReportUnexpected() =>
        Report(new(ClientOutcome.LoadFailure, UiText.Get("操作未能完成。当前草稿已保留，请检查开发日志或重新读取。")));

    // Selection intentionally clears on any query, layout, reload or projection replacement.
    // A matching ID never carries a draft/token into a different entry lifecycle.
    private void ClearSelection()
    {
        SelectionVersion++;
        Changed(nameof(SelectionVersion));
    }

    // Remember overrides made during startup. A failed read never enables writes.
    private NativeTheme? pendingTheme;
    private string? pendingLayout, pendingSort;
    private Task preferenceSaves = Task.CompletedTask;
    private Task<ClientPreferences>? startupPreferences;

    public ClientPreferences Preferences { get; private set; } = new();
    public IReadOnlyList<SavedFilter> SavedFilters => Preferences.Filters;
    public string Layout => Preferences.Layout;
    public NativeTheme Theme => Preferences.Theme;
    public PreferenceInitialization PreferenceState { get; private set; }
    public bool CanManageFilters => PreferenceState == PreferenceInitialization.Ready && IsLoaded && !disposed;

    private void AppearanceChanged()
    {
        Changed(nameof(Preferences));
        Changed(nameof(SavedFilters));
        Changed(nameof(Layout));
        Changed(nameof(Theme));
        Changed(nameof(PreferenceState));
        Changed(nameof(CanManageFilters));
    }

    // Called before the window exists. Reuse the validated read when the workspace opens.
    public async Task PrepareStartupThemeAsync()
    {
        if (disposed || PreferenceState != PreferenceInitialization.Uninitialized) return;
        try
        {
            var saved = await (startupPreferences ??= ReadPreferencesAsync());
            if (!disposed && PreferenceState == PreferenceInitialization.Uninitialized && pendingTheme is null)
                Preferences = Preferences with { Theme = saved.Theme };
        }
        catch (Exception) { /* InitializeAsync observes the same failure once the window can report it. */ }

        async Task<ClientPreferences> ReadPreferencesAsync() => await preferencesStore.LoadAsync(lifetime.Token);
    }

    public async Task InitializeAsync()
    {
        if (disposed || PreferenceState != PreferenceInitialization.Uninitialized) return;
        PreferenceState = PreferenceInitialization.Loading;
        AppearanceChanged();
        var firstQuerySucceeded = await ReloadAsync();
        var firstGeneration = publishedSearchGeneration;
        if (disposed) return;
        try
        {
            var load = startupPreferences ?? preferencesStore.LoadAsync(lifetime.Token);
            startupPreferences = null;
            var loaded = await load;
            if (disposed) return;
            Preferences = loaded with
            {
                Theme = pendingTheme ?? loaded.Theme,
                Layout = pendingLayout ?? loaded.Layout,
                Sort = pendingSort ?? loaded.Sort
            };
            PreferenceState = PreferenceInitialization.Ready;
            AppearanceChanged();
            ClearSelection();
            if (pendingTheme.HasValue || pendingLayout is not null || pendingSort is not null)
                await QueuePreferencesSave();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            DataIsolationException or ArgumentException)
        {
            PreferenceState = PreferenceInitialization.LoadFailed;
            Report(new(ClientOutcome.ValidationFailure, UiText.Get("界面偏好无法读取，旧文件未覆盖。外观更改仅本次有效；本次运行不再写入偏好。")));
            AppearanceChanged();
        }
        if (disposed) return;
        if (!firstQuerySucceeded || firstGeneration != search.Version || Query.Sort != Preferences.Sort)
            await SetQueryAsync(Query with { Sort = Preferences.Sort });
    }

    public Task ChangeAppearanceAsync(NativeTheme theme, string layout)
    {
        if (disposed) return Task.CompletedTask;
        if (PreferenceState != PreferenceInitialization.Ready)
        {
            if (theme != Preferences.Theme) pendingTheme = theme;
            if (layout != Preferences.Layout) pendingLayout = layout;
        }
        var previous = Preferences;
        Preferences = Preferences with { Theme = theme, Layout = layout };
        if (theme != previous.Theme) Changed(nameof(Theme));
        if (layout != previous.Layout)
        {
            ClearSelection();
            Changed(nameof(Layout));
        }
        Changed(nameof(Preferences));
        return QueuePreferencesSave();
    }

    public async Task SaveFilterAsync(string name)
    {
        if (!CanManageFilters) return;
        var next = Preferences with
        {
            SavedFilters = Preferences.Filters.Add(new(Guid.NewGuid().ToString("N"), name.Trim(), Query))
        };
        try
        {
            PreferenceValidation.Validate(next);
            Preferences = next;
            Changed(nameof(SavedFilters));
            await QueuePreferencesSave();
        }
        catch (InvalidDataException e)
        {
            Report(new(ClientOutcome.ValidationFailure, e.Message));
        }
    }

    public Task RemoveFilterAsync(string id)
    {
        if (!CanManageFilters) return Task.CompletedTask;
        Preferences = Preferences with { SavedFilters = [.. Preferences.Filters.Where(f => f.Id != id)] };
        Changed(nameof(SavedFilters));
        return QueuePreferencesSave();
    }

    private Task QueuePreferencesSave()
    {
        if (PreferenceState != PreferenceInitialization.Ready || disposed || !IsLoaded)
            return Task.CompletedTask;
        var captured = Preferences;
        var previous = preferenceSaves;
        return ViewCommand.Track(ref preferenceSaves, async () =>
        {
            await previous;
            try
            {
                await preferencesStore.SaveAsync(captured, lifetime.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                if (!disposed) Report(new(ClientOutcome.IoFailure, UiText.Get("界面偏好未能保存；书架数据不受影响。")));
            }
        });
    }

    public async Task<bool> ReloadAsync()
    {
        if (IsDirty || IsSaving || IsLoading || disposed) return false;
        reload = ReloadPhase.Opening;
        NotifyGroup(LoadProperties);
        StateChanged();
        ClearSelection();
        search.Cancel();
        detail.Cancel();
        Changed(nameof(IsSearching));
        Changed(nameof(IsDetailsLoading));
        try
        {
            var loaded = await client.LoadAsync(lifetime.Token);
            if (disposed) return false;
            Report(loaded);
            SetDraft(null);
            if (!IsLoaded)
            {
                shelf.Publish(new([], 0, [], []), null);
                displayedSessionLibrary = null;
                publishedSearchGeneration = 0;
                NotifyResults();
                return false;
            }
            reload = ReloadPhase.Projecting;
            return await SearchCoreAsync(reportFailure: true) == RefreshOutcome.Success;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            reload = ReloadPhase.Idle;
            NotifyGroup(LoadProperties);
            StateChanged();
        }
    }

    public Task BrowseFolderAsync(Guid? id)
    {
        if (id != null && id != Guid.Empty && client.CurrentSnapshot?.Folders.Any(f => f.Id == id) != true)
            return Task.CompletedTask;
        requestedFolder = id == Guid.Empty ? null : id;
        gamesOnly = false;
        return SetQueryAsync(new(Sort: Query.Sort));
    }

    // Scope belongs to navigation, not to the saved filter or the library layout on disk.
    public Task BrowseGamesAsync()
    {
        gamesOnly = true;
        return SetQueryAsync(Query with { Status = "all" });
    }

    public Task SetQueryAsync(LibraryQuery value)
    {
        if (disposed) return Task.CompletedTask;
        var previous = search.Version;
        // Coalesce typing. A completed choice (sort, favorite, clear) has no further keystroke to wait for.
        var debounce = value.Text.Length != 0 && value.Text != Query.Text
            || value.Category.Length != 0 && value.Category != Query.Category
            || value.Tag.Length != 0 && value.Tag != Query.Tag;
        Query = value;
        if (Preferences.Sort != value.Sort)
        {
            Preferences = Preferences with { Sort = value.Sort };
            if (PreferenceState != PreferenceInitialization.Ready) pendingSort = value.Sort;
            _ = QueuePreferencesSave();
        }
        ClearSelection();
        Changed(nameof(Query));
        // An observer may already have submitted a newer filter.
        return search.Version == previous && reload != ReloadPhase.Opening
            ? SearchCoreAsync(reportFailure: true, debounce: debounce) : Task.CompletedTask;
    }

    public Task SearchAsync() => SearchCoreAsync(reportFailure: true, debounce: true);

    // Refresh the committed in-memory projection, never reload the application-owned writer
    // or replace a Details draft. The existing shell tick supplies the latest snapshot:
    // one query may be in flight; busy/superseded updates are retried on a later tick.
    public Task SynchronizeSessionLibraryAsync(LibrarySnapshot? snapshot)
    {
        if (snapshot is null || ReferenceEquals(snapshot, displayedSessionLibrary)
            || !IsLoaded || !CanReload || IsSearching || !sessionLibraryRefresh.IsCompleted)
            return Task.CompletedTask;
        return sessionLibraryRefresh = SearchCoreAsync(reportFailure: false, preserveSelection: true,
            session: snapshot);
    }

    public void RefreshPreparedCover(string workId, ImageAddress? key)
    {
        if (disposed) return;
        var banner = ContinuePlaying;
        shelf.UpdateCover(workId, key);
        if (!ReferenceEquals(banner, ContinuePlaying)) Changed(nameof(ContinuePlaying));
    }

    private void NotifyResults()
    {
        Changed(nameof(FolderName));
        Changed(nameof(StatusCounts));
        Changed(nameof(Rows));
        Changed(nameof(Items));
        Changed(nameof(Categories));
        Changed(nameof(Tags));
        Changed(nameof(LastQueryMilliseconds));
        Changed(nameof(EmptyText));
    }

    private void SearchStateChanged()
    {
        Changed(nameof(IsSearching));
        Changed(nameof(IsEmpty));
        Changed(nameof(CountText));
    }

    private async Task<RefreshOutcome> SearchCoreAsync(bool reportFailure, bool preserveSelection = false,
        bool debounce = false, LibrarySnapshot? session = null)
    {
        if (!IsLoaded || disposed) return RefreshOutcome.Superseded;
        var requested = Query;
        var path = requestedFolder ?? Guid.Empty;
        var includeSubfolders = gamesOnly;
        var outcome = RefreshOutcome.Superseded;
        await search.RunAsync(async cancellation =>
        {
            SearchStateChanged();
            cancellation.ThrowIfCancellationRequested();
            if (debounce) await Task.Delay(120, cancellation);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            // Take the snapshot BEFORE QueryAsync: a commit during the read must still be seen on the next tick.
            var snapshot = client.CurrentSnapshot ?? session;
            var query = snapshot is { Folders.IsEmpty: false }
                ? requested with { ShelfPath = path, IncludeSubfolders = includeSubfolders }
                : requested;
            var answer = await client.QueryAsync(query, cancellation);
            cancellation.ThrowIfCancellationRequested();
            var saved = await shelf.ReadSavedCoversAsync(answer.Items, cancellation);
            cancellation.ThrowIfCancellationRequested();
            LastQueryMilliseconds = timer.Elapsed.TotalMilliseconds;
            shelf.Publish(answer, saved);
            requestedFolder = answer.CurrentFolder?.Id;
            displayedSessionLibrary = snapshot;
            publishedSearchGeneration = search.Version;
            if (!preserveSelection) ClearSelection();
            NotifyResults();
        }, failure =>
        {
            if (failure is null)
                outcome = RefreshOutcome.Success;
            else if (failure is not OperationCanceledException)
            {
                outcome = RefreshOutcome.Failed;
                if (reportFailure) ReportUnexpected();
            }
            SearchStateChanged();
        });
        return outcome;
    }

    public async Task<bool> ResolveUnsavedAsync(Func<Task<UnsavedChoice>> choose)
    {
        await write.Pending;
        if (!IsDirty) return !disposed;
        var revision = draftRevision;
        var choice = await choose();
        if (disposed || IsSaving || draftRevision != revision) return false;
        if (choice == UnsavedChoice.Save) return (await SaveAsync()).IsCommitted;
        if (choice != UnsavedChoice.Discard) return false;
        CancelDraft();
        return !IsDirty;
    }

    public void CancelDraft()
    {
        if (!disposed && !IsSaving && Draft is not null) SetDraft(new(Draft.Source));
    }

    public async Task CancelAndReloadDetailsAsync()
    {
        CancelDraft();
        if (SelectedId is { } id)
            await NavigateAsync(WorkspacePage.Details, id, () => Task.FromResult(UnsavedChoice.Stay), Section);
    }

    public async Task<bool> NavigateAsync(WorkspacePage destination, string? id, Func<Task<UnsavedChoice>> choose,
        WorkspacePage returnTo = WorkspacePage.Library)
    {
        if (disposed || !await ResolveUnsavedAsync(choose)) return false;
        if (destination != WorkspacePage.Details || id is null || !IsLoaded)
        {
            if (!detail.Cancel()) return false;
            if (destination != WorkspacePage.Details) Display(null);
            Changed(nameof(IsDetailsLoading));
            return destination != WorkspacePage.Details;
        }
        var opened = false;
        var revision = draftRevision;
        EntryVersion? original = Draft?.Source.Id == id ? Draft.Source.Version : null;
        await detail.RunAsync(async cancellation =>
        {
            Changed(nameof(IsDetailsLoading));
            cancellation.ThrowIfCancellationRequested();
            var details = await client.DetailsAsync(id, cancellation);
            if (cancellation.IsCancellationRequested || revision != draftRevision) return;
            if (original is not null && original != details.Version)
            {
                Report(new(ClientOutcome.Conflict, UiText.Get("条目生命周期已变化，未覆盖当前草稿。请返回书架后重新打开。")));
                return;
            }
            Display(new(details));
            opened = true;
        }, error =>
        {
            if (error is not null and not OperationCanceledException) ReportUnexpected();
            Changed(nameof(IsDetailsLoading));
        });
        return opened;

        void Display(PersonalDraft? next)
        {
            // Commit the whole destination before observers choose a page and rail item.
            Section = destination == WorkspacePage.Installations
                ? Page == WorkspacePage.Details ? Section : WorkspacePage.Library
                : ShellNavigationPolicy.Parent(destination, returnTo) ?? destination;
            Page = destination;
            SelectedId = next?.Source.Id;
            SetDraft(next);
            Changed(nameof(SelectedId));
            Changed(nameof(Page));
        }
    }

    private void SetDraft(PersonalDraft? value)
    {
        draftRevision++;
        if (Draft is not null) Draft.PropertyChanged -= DraftChanged;
        Draft = value;
        if (Draft is not null) Draft.PropertyChanged += DraftChanged;
        Changed(nameof(Draft));
        Changed(nameof(CanEditDetails));
        Changed(nameof(IsDirty));
        Changed(nameof(CanSave));
    }

    private void DraftChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PersonalDraft.IsDirty)) return;
        draftRevision++;
        Changed(nameof(IsDirty));
        Changed(nameof(CanSave));
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        search.Cancel(close: true);
        detail.Cancel(close: true);
        await write.Pending;
        await sessionLibraryRefresh;
        displayedSessionLibrary = null;
        await preferenceSaves;
        lifetime.Cancel();
        if (Draft is not null) Draft.PropertyChanged -= DraftChanged;
        lifetime.Dispose();
    }
}
