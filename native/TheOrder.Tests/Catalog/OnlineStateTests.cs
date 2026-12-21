using System.Collections.Immutable;
using System.Net;
using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Infrastructure.Online;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using Xunit;

namespace TheOrder.Tests;

public sealed class OnlineStateTests
{
    private static WorkMetadata Work(string id = "86", string title = "Synthetic") =>
        new(id, title, "", [], [], null, null, null, "Description", null, null, [], [], [], [], [],
            null, null, TransactionDifferentialTests.Clock);

    private sealed class Catalog : IOnlineCatalog
    {
        public Func<string, string?, CancellationToken, Task<OnlinePage>> Search = (_, _, _) =>
            Task.FromResult(new OnlinePage([], null));
        public Func<string, bool, CancellationToken, Task<WorkMetadata>> Detail = (id, _, _) =>
            Task.FromResult(Work(id));

        public Task<OnlinePage> SearchAsync(string q, string? c, CancellationToken token) => Search(q, c, token);

        public Task<WorkMetadata> DetailsAsync(string id, bool refresh, CancellationToken c) => Detail(id, refresh, c);

        public Task Connection = Task.CompletedTask;

        public Task TestConnectionAsync(CancellationToken c) => Connection;

        public void ClearCache() { }
    }

    private sealed class Lab : IAsyncDisposable
    {
        public readonly TransactionProfile Profile = new();
        public readonly Catalog Catalog = new();
        public readonly OfflineLibraryClient Offline;
        public readonly WorkspaceViewModel Workspace;
        public readonly OnlineViewModel Online;
        public readonly OnlineLibraryClient Library;
        private readonly HttpClient http =
            new(new OnlineTransportTests.Handler((_, _) => Task.FromResult(OnlineTransportTests.Json("{}"))));

        public Lab(INextMoeSettings? credentials = null)
        {
            var config = new NativeConfiguration(Profile.Root);
            var rules = new LegacyClientTextRules();
            Offline = new(ct => NativeProfileStore.OpenLibraryAsync(new NativeLibraryCodec(), config, ct), rules);
            Workspace = new(Offline, new IsolatedUiPreferencesStore(config));
            Library = new(Offline, Catalog);
            Online = new(Catalog, credentials ?? NextMoeAuthTests.KeyAccess(new OnlineTransportTests.Credential()),
                Library, Workspace);
        }

        public async ValueTask DisposeAsync()
        {
            await Online.DisposeAsync();
            await Workspace.DisposeAsync();
            await Offline.DisposeAsync();
            http.Dispose();
            Profile.Dispose();
        }
    }

    [Fact]
    public async Task AccessChangedOutsideThePageWhileTestingDoesNotLeaveSettingsBusy()
    {
        var store = new OnlineTransportTests.Credential();
        var credentials = NextMoeAuthTests.KeyAccess(store);
        await using var lab = new Lab(credentials);
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Catalog.Connection = delayed.Task;
        var pending = lab.Online.TestConnectionAsync();
        Assert.True(lab.Online.SettingsBusy);
        await credentials.ClearAsync(default);
        delayed.SetResult();
        await pending;
        Assert.False(lab.Online.SettingsBusy);
        Assert.Equal(OnlineState.Idle, lab.Online.ConnectionState);
        await lab.Online.TestConnectionAsync();
        Assert.Equal(OnlineState.Loaded, lab.Online.ConnectionState);
    }

    [Theory]
    [InlineData("#86")]
    [InlineData("https://www.kungal.com/galgame/86")]
    [InlineData("https://api.nextmoe.dev/v2/catalog/works/86")]
    public async Task ExplicitReferenceLoadsExactWorkWithoutTitleSearchOrLibraryMutation(string query)
    {
        await using var lab = new Lab();
        await lab.Workspace.InitializeAsync();
        Assert.True((await lab.Library.AddAsync("77", default)).IsCommitted);
        var before = File.ReadAllBytes(lab.Profile.Main);
        int details = 0;
        lab.Catalog.Search = (_, _, _) => throw new InvalidOperationException("Must not search references as titles");
        lab.Catalog.Detail = (id, _, _) =>
        {
            details++;
            Assert.Equal("86", id);
            return Task.FromResult(Work(id) with { Developers = ["Studio"] });
        };
        lab.Online.Query = query;
        await lab.Online.SearchAsync();
        await lab.Online.SearchAsync(true);
        var card = Assert.Single(lab.Online.Items);
        Assert.Equal("86", card.Id);
        Assert.Equal("#86", card.CatalogNumber);
        Assert.Equal("Studio", card.Subtitle);
        Assert.Equal(1, details);
        Assert.False(lab.Online.CanLoadMore);
        Assert.Equal(before, File.ReadAllBytes(lab.Profile.Main));
    }

    [Theory]
    [InlineData("1984")]
    [InlineData("#Synthetic")]
    public async Task NumericOrHashPrefixedGameTitleIsNotMisinterpretedAsAnId(string query)
    {
        await using var lab = new Lab();
        lab.Catalog.Detail = (_, _, _) => throw new InvalidOperationException("Numeric titles remain searchable");
        lab.Catalog.Search = (q, _, _) =>
        {
            Assert.Equal(query, q);
            return Task.FromResult(new OnlinePage([Work("99", query)], null));
        };
        lab.Online.Query = query;
        await lab.Online.SearchAsync();
        Assert.Equal("99", Assert.Single(lab.Online.Items).Id);
    }

    [Theory]
    [InlineData("#0")]
    [InlineData("https://evil.test/galgame/86")]
    [InlineData("https://www.kungal.com/galgame/86?secret=example")]
    [InlineData("http://www.kungal.com/galgame/86")]
    public async Task InvalidReferenceDoesNotSendNetworkRequest(string query)
    {
        await using var lab = new Lab();
        int requests = 0;
        lab.Catalog.Search = (_, _, _) =>
        {
            requests++;
            return Task.FromResult(new OnlinePage([], null));
        };
        lab.Catalog.Detail = (_, _, _) =>
        {
            requests++;
            return Task.FromResult(Work());
        };
        lab.Online.Query = query;
        await lab.Online.SearchAsync();
        Assert.Equal(0, requests);
        Assert.Empty(lab.Online.Items);
        Assert.Equal(OnlineState.Error, lab.Online.SearchState);
    }

    [Theory]
    [InlineData(OnlineFailure.NotFound)]
    [InlineData(OnlineFailure.Offline)]
    public async Task DirectLookupFailureIsNotPresentedAsAnEmptySearch(OnlineFailure failure)
    {
        await using var lab = new Lab();
        lab.Catalog.Detail = (_, _, _) => throw new OnlineException(failure);
        lab.Online.Query = "#86";
        await lab.Online.SearchAsync();
        Assert.Empty(lab.Online.Items);
        Assert.NotEqual(OnlineState.Empty, lab.Online.SearchState);
        Assert.Equal(new OnlineException(failure).Message, lab.Online.SearchMessage);
    }

    [Fact]
    public async Task LateDirectLookupCannotReplaceAChangedQuery()
    {
        await using var lab = new Lab();
        var pending = new TaskCompletionSource<WorkMetadata>();
        lab.Catalog.Detail = (_, _, _) => pending.Task;
        lab.Catalog.Search = (_, _, _) => Task.FromResult(new OnlinePage([Work("2")], null));
        lab.Online.Query = "#86";
        var old = lab.Online.SearchAsync();
        lab.Online.Query = "new title";
        await lab.Online.SearchAsync();
        pending.SetResult(Work());
        await old;
        Assert.Equal("2", Assert.Single(lab.Online.Items).Id);
        Assert.Equal(OnlineState.Loaded, lab.Online.SearchState);
    }

    [Fact]
    public async Task RapidQueryLateCompletionCannotReplaceNewQuery()
    {
        await using var lab = new Lab();
        var old = new TaskCompletionSource<OnlinePage>();
        lab.Catalog.Search = (q, _, _) => q == "A" ? old.Task : Task.FromResult(new OnlinePage([Work("2")], null));
        lab.Online.Query = "A";
        var first = lab.Online.SearchAsync();
        lab.Online.Query = "AB";
        await lab.Online.SearchAsync();
        old.SetResult(new([Work("1")], "cur_old"));
        await first;
        Assert.Equal("2", Assert.Single(lab.Online.Items).Id);
        Assert.Equal(OnlineState.Loaded, lab.Online.SearchState);
        Assert.False(lab.Online.CanLoadMore);
    }

    [Fact]
    public async Task SearchStartedByQueryChangeBelongsToTheNewText()
    {
        await using var lab = new Lab();
        lab.Catalog.Search = (query, _, _) => Task.FromResult(new OnlinePage([Work("23", query)], null));
        Task? pending = null;
        lab.Online.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OnlineViewModel.Query)) pending = lab.Online.SearchAsync();
        };
        lab.Online.Query = "replacement";
        await pending!;
        Assert.Equal("replacement", Assert.Single(lab.Online.Items).Title);
        Assert.Equal(OnlineState.Loaded, lab.Online.SearchState);
    }

    [Fact]
    public async Task EditingLoadedQueryReturnsToIdleBeforeNextRequest()
    {
        await using var lab = new Lab();
        lab.Catalog.Search = (_, _, _) => Task.FromResult(new OnlinePage([Work()], "cur_next"));
        lab.Online.Query = "old";
        await lab.Online.SearchAsync();
        Assert.Equal(OnlineState.Loaded, lab.Online.SearchState);
        lab.Online.Query = "new";
        Assert.Empty(lab.Online.Items);
        Assert.Equal(OnlineState.Idle, lab.Online.SearchState);
        Assert.False(lab.Online.SearchBusy);
        Assert.False(lab.Online.CanLoadMore);
    }

    [Fact]
    public async Task CredentialRemovalClearsPriorConnectionAndRemotePresentation()
    {
        await using var lab = new Lab();
        lab.Catalog.Search = (_, _, _) => Task.FromResult(new OnlinePage([Work()], "cur_next"));
        lab.Catalog.Detail = (_, _, _) => Task.FromResult(Work() with
        {
            CoverUrl = "https://images.example/cover.png"
        });
        lab.Online.Query = "old";
        await lab.Online.SearchAsync();
        await using var reader = CatalogPreparationTests.Reader(lab.Catalog);
        var selection = lab.Online.Discovery;
        var request = selection.Begin();
        Assert.Equal("86", (await selection.ReadAsync(reader, "86", request))!.Work.Id);
        await lab.Online.TestConnectionAsync();
        Assert.Equal(OnlineState.Loaded, lab.Online.ConnectionState);
        Assert.NotNull(lab.Online.DetailCoverKey);
        await lab.Online.ClearCredentialAsync();
        Assert.False(lab.Online.HasCredential);
        Assert.Equal(OnlineState.Idle, lab.Online.ConnectionState);
        Assert.DoesNotContain("连接成功", lab.Online.ConnectionMessage);
        Assert.Null(selection.Entry);
        Assert.Null(lab.Online.DetailCoverKey);
        Assert.False(selection.Active);
        Assert.True(request.IsCancellationRequested);
        Assert.Equal(OnlineState.Idle, lab.Online.SearchState);
        Assert.Empty(lab.Online.Items);
        Assert.False(lab.Online.CanLoadMore);
    }

    [Fact]
    public async Task PaginationKeepsExistingCardsAndCannotCrossAccountBoundaries()
    {
        var store = new OnlineTransportTests.Credential();
        var credentials = NextMoeAuthTests.KeyAccess(store);
        await using var lab = new Lab(credentials);
        int calls = 0;
        lab.Catalog.Search = (_, _, _) => Task.FromResult(new OnlinePage(
            [Work("1"), Work((++calls).ToString())], "next-" + calls));
        lab.Online.Query = "game";
        await lab.Online.SearchAsync();
        var rows = lab.Online.Items;
        var first = Assert.Single(rows);
        await lab.Online.SearchAsync(true);
        await credentials.ClearAsync(default);
        Assert.False(lab.Online.CanLoadMore);
        Assert.Same(rows, lab.Online.Items);
        Assert.Same(first, rows[0]);
        Assert.Equal(2, rows.Count);
        await lab.Online.SearchAsync(true);
        Assert.Empty(lab.Online.Items);
        Assert.Equal(2, calls);
        Assert.Equal(OnlineState.Idle, lab.Online.SearchState);
    }

    [Fact]
    public async Task OldPageTwoCannotReplaceNewPageOneAndOverlapIsSuppressed()
    {
        await using var lab = new Lab();
        var old = new TaskCompletionSource<OnlinePage>();
        int requests = 0;
        lab.Catalog.Search = (q, cursor, _) =>
        {
            requests++;
            return cursor is not null
                ? old.Task
                : Task.FromResult(new OnlinePage([Work(q == "A" ? "1" : "2")], "cur_next"));
        };
        lab.Online.Query = "A";
        await lab.Online.SearchAsync();
        var more = lab.Online.SearchAsync(true);
        await lab.Online.SearchAsync(true);
        Assert.Equal(2, requests);
        lab.Online.Query = "B";
        await lab.Online.SearchAsync();
        old.SetResult(new([Work("3")], null));
        await more;
        Assert.Equal("2", Assert.Single(lab.Online.Items).Id);
    }

    [Fact]
    public async Task CancelCannotRelabelTheReplacementSearchStartedByItsCallback()
    {
        await using var lab = new Lab();
        var held = new TaskCompletionSource<OnlinePage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? replacement = null;
        lab.Catalog.Search = (query, _, token) =>
        {
            if (query == "second") return Task.FromResult(new OnlinePage([Work("2")], null));
            token.Register(() =>
            {
                lab.Online.Query = "second";
                replacement = lab.Online.SearchAsync();
            });
            return held.Task;
        };
        lab.Online.Query = "first";
        var retired = lab.Online.SearchAsync();
        lab.Online.CancelSearch();
        held.SetResult(new([Work("1")], null));
        await Task.WhenAll(retired, replacement!);
        Assert.Equal("2", Assert.Single(lab.Online.Items).Id);
        Assert.Equal(OnlineState.Loaded, lab.Online.SearchState);
        Assert.Contains("1", lab.Online.SearchMessage);
    }

    [Fact]
    public async Task CancellationFromFirstAppendKeepsCursorAndRetriesOnlyUnpublishedRows()
    {
        await using var lab = new Lab();
        lab.Catalog.Search = (_, cursor, _) => Task.FromResult(cursor is null
            ? new OnlinePage([Work("1")], "page-2")
            : new OnlinePage([Work("2"), Work("3"), Work("2")], "page-3"));
        lab.Online.Query = "A";
        await lab.Online.SearchAsync();
        var rows = lab.Online.Items;
        var changes = Assert.IsAssignableFrom<System.Collections.Specialized.INotifyCollectionChanged>(rows);
        changes.CollectionChanged += (_, _) =>
        {
            if (rows.Count == 2) lab.Online.CancelSearch();
        };

        await lab.Online.SearchAsync(true);
        Assert.Equal(["1", "2"], rows.Select(row => row.Id));
        Assert.Equal("page-2", lab.Online.PaginationCursor);
        await lab.Online.SearchAsync(true);
        Assert.Same(rows, lab.Online.Items);
        Assert.Equal(["1", "2", "3"], rows.Select(row => row.Id));
        Assert.Equal("page-3", lab.Online.PaginationCursor);
    }

    [Fact]
    public async Task DuplicateItemsAndCursorLoopsAreBounded()
    {
        await using var lab = new Lab();
        lab.Catalog.Search = (_, _, _) => Task.FromResult(new OnlinePage([Work(), Work()], "cur_repeat"));
        lab.Online.Query = "A";
        await lab.Online.SearchAsync();
        await lab.Online.SearchAsync(true);
        Assert.Single(lab.Online.Items);
        Assert.False(lab.Online.CanLoadMore);
        Assert.Contains("重复", lab.Online.SearchMessage);
    }

    [Theory]
    [InlineData(OnlineFailure.Offline, OnlineState.Offline)]
    [InlineData(OnlineFailure.Unauthorized, OnlineState.Unauthorized)]
    [InlineData(OnlineFailure.RateLimited, OnlineState.RateLimited)]
    [InlineData(OnlineFailure.Server, OnlineState.Error)]
    public async Task ExplicitStatesRetryAndNeverDeleteLocalData(OnlineFailure failure, OnlineState expected)
    {
        await using var lab = new Lab();
        await lab.Workspace.InitializeAsync();
        await lab.Library.AddAsync("86", default);
        var before = File.ReadAllBytes(lab.Profile.Main);
        lab.Catalog.Search = (_, _, _) => throw new OnlineException(failure);
        lab.Online.Query = "A";
        await lab.Online.SearchAsync();
        Assert.Equal(expected, lab.Online.SearchState);
        lab.Catalog.Detail = (_, _, _) => throw new OnlineException(failure);
        var entry = Assert.Single((await lab.Offline.QueryAsync(new(), default)).Items);
        await Assert.ThrowsAsync<OnlineException>(() => lab.Library.RefreshAsync(entry.Id, default));
        Assert.Equal(before, File.ReadAllBytes(lab.Profile.Main));
        lab.Catalog.Search = (_, _, _) => Task.FromResult(new OnlinePage([], null));
        await lab.Online.SearchAsync();
        Assert.Equal(OnlineState.Empty, lab.Online.SearchState);
    }

    [Fact]
    public async Task DiscoveryKeepsIdleAndCompletedSearchMessagesOnNavigation()
    {
        await using var lab = new Lab();
        lab.Online.Leave();
        Assert.Empty(lab.Online.SearchMessage);

        lab.Catalog.Search = (_, _, _) => Task.FromResult(new OnlinePage([Work()], null));
        lab.Online.Query = "sample";
        Assert.Empty(lab.Online.SearchMessage);
        await lab.Online.SearchAsync();
        var message = lab.Online.SearchMessage;
        lab.Online.Leave();

        Assert.Equal(OnlineState.Loaded, lab.Online.SearchState);
        Assert.Equal(message, lab.Online.SearchMessage);
        Assert.Single(lab.Online.Items);
    }

    [Fact]
    public async Task CancelLeaveAndCloseCancelNetworkWithoutError()
    {
        await using var lab = new Lab();
        bool cancelled = false;
        lab.Catalog.Search = async (_, _, c) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, c);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }
            return new([], null);
        };
        lab.Online.Query = "A";
        var task = lab.Online.SearchAsync();
        lab.Online.Leave();
        await task;
        Assert.True(cancelled);
        Assert.Equal(OnlineState.Idle, lab.Online.SearchState);
        Assert.False(lab.Online.SearchBusy);
        task = lab.Online.SearchAsync();
        await lab.Online.DisposeAsync();
        await task;
    }

    [Fact]
    public async Task LateDetailsAndSourceCannotOverwriteNewSelection()
    {
        await using var lab = new Lab();
        var old = new TaskCompletionSource<WorkMetadata>();
        lab.Catalog.Detail = (id, _, _) => id == "1" ? old.Task : Task.FromResult(Work("2") with
        {
            CoverUrl = "https://images.example/b.png"
        });
        var selection = lab.Online.Discovery;
        // A memory hit on the second work can overtake the first cold read.
        await using var reader = CatalogPreparationTests.Reader(lab.Catalog);
        await reader.GetAsync("2");
        var stale = selection.Begin();
        var first = selection.ReadAsync(reader, "1", stale);
        Assert.False(first.IsCompleted);
        var latest = await selection.ReadAsync(reader, "2", selection.Begin());
        var key = lab.Online.DetailCoverKey;
        Assert.NotNull(key);
        old.SetResult(Work("1") with { CoverUrl = "https://images.example/a.png" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(selection.Accepts(stale));
        Assert.Same(latest, selection.Entry);
        Assert.Equal("2", selection.Entry!.Work.Id);
        Assert.Equal(key, lab.Online.DetailCoverKey);
    }

    [Fact]
    public async Task WishlistDuplicateRefreshPersonalStateRestartAndRemoval()
    {
        await using var lab = new Lab();
        await lab.Workspace.InitializeAsync();
        Assert.True((await lab.Library.AddAsync("86", default)).IsCommitted);
        await lab.Library.AddAsync("86", default);
        var item = Assert.Single((await lab.Offline.QueryAsync(new(View: "wishlist"), default)).Items);
        Assert.Equal(0, item.InstallationCount);
        var details = await lab.Offline.DetailsAsync(item.Id, default);
        await lab.Offline.SaveAsync(details,
            new("Personal title", "completed", "9", true, "Keep notes", "My category", "Personal tag"), default);
        lab.Catalog.Detail = (_, _, _) => Task.FromResult(Work("86", "New online title"));
        await lab.Library.RefreshAsync(item.Id, default);
        await lab.Offline.LoadAsync(default);
        var after = await lab.Offline.DetailsAsync(item.Id, default);
        Assert.Equal("Personal title", after.Entry.Name);
        Assert.Equal("Keep notes", after.Entry.Notes);
        Assert.Equal("New online title", after.Entry.Metadata!.Title);
        await lab.Library.RemoveWishlistAsync(item.Id, default);
        Assert.Empty((await lab.Offline.QueryAsync(new(), default)).Items);
    }

    [Fact]
    public async Task NewPersonalRenameInvalidatesDelayedRefresh()
    {
        await using var lab = new Lab();
        await lab.Workspace.InitializeAsync();
        await lab.Library.AddAsync("86", default);
        var entry = Assert.Single((await lab.Offline.QueryAsync(new(), default)).Items);
        var waiting = new TaskCompletionSource<WorkMetadata>();
        var entered = new TaskCompletionSource();
        lab.Catalog.Detail = (_, _, _) =>
        {
            entered.SetResult();
            return waiting.Task;
        };
        var refresh = lab.Library.RefreshAsync(entry.Id, default);
        await entered.Task;
        var details = await lab.Offline.DetailsAsync(entry.Id, default);
        await lab.Offline.SaveAsync(details, new("New user intent", "planned", "", false, "", "", ""), default);
        waiting.SetResult(Work("86", "Old response"));
        Assert.Equal(ClientOutcome.Conflict, (await refresh).Outcome);
        Assert.Equal("New user intent", (await lab.Offline.DetailsAsync(entry.Id, default)).Entry.Name);
    }

    [Fact]
    public async Task ClosingTheCatalogCannotCancelAnUnrelatedShelfEdit()
    {
        await using var lab = new Lab();
        await lab.Workspace.InitializeAsync();

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var save = lab.Workspace.ApplyLibraryChangeAsync(async token =>
        {
            await release.Task;
            token.ThrowIfCancellationRequested();
            return new(ClientOutcome.Committed, "saved");
        });
        Assert.True(lab.Workspace.IsSaving);
        await lab.Online.DisposeAsync();
        release.SetResult();
        Assert.True((await save).IsCommitted);
    }

    [Fact]
    public async Task RefreshOwnsItsReceiptAndIsCancelledOnLeave()
    {
        await using var lab = new Lab();
        await lab.Workspace.InitializeAsync();
        await lab.Online.AddWishlistAsync("86");
        var id = Assert.Single(lab.Workspace.Items).Id;

        lab.Catalog.Detail = (_, _, _) => Task.FromResult(Work(title: "Current"));
        Assert.True(await lab.Online.RefreshEntryAsync(id));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Catalog.Detail = async (_, _, cancellation) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, cancellation);
            return Work(title: "Cancelled");
        };
        var refresh = lab.Online.RefreshEntryAsync(id);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await lab.Online.RefreshEntryAsync(id));
        lab.Online.Leave();

        Assert.False(await refresh.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(ClientOutcome.Cancelled, lab.Workspace.PersistenceResult?.Outcome);
        Assert.Equal("Current", (await lab.Offline.DetailsAsync(id, default)).Entry.Metadata!.Title);
    }
}
