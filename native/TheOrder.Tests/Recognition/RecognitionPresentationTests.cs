using TheOrder.Application;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Infrastructure.Recognition;
using TheOrder.Presentation;
using Xunit;
using static TheOrder.Tests.RecognitionReviewTests;
using static TheOrder.Tests.RecognitionBoundaryTests;

namespace TheOrder.Tests;

public sealed class RecognitionPresentationTests
{
    private sealed class Preferences : IUiPreferencesStore
    {
        public Task<ClientPreferences> LoadAsync(CancellationToken token) => Task.FromResult(new ClientPreferences());

        public Task SaveAsync(ClientPreferences value, CancellationToken token) => Task.CompletedTask;
    }

    private static WorkspaceViewModel Workspace(Lab lab) => new(lab.Offline, new Preferences());

    private static RecognitionViewModel Vm(Lab lab, WorkspaceViewModel workspace) =>
        new(lab.Offline, lab.Queue, lab.Reviews, lab.Catalog, lab.Credentials.AuthContext, workspace,
            new SessionMediaIdentityDecisions());

    [Fact]
    public async Task ManualReviewBelongsToOneGameEvenDuringQueueUpdates()
    {
        await using var lab = new Lab();
        await lab.Init();
        var id = await lab.Recognize();
        await using var workspace = Workspace(lab);
        await using var vm = Vm(lab, workspace);
        vm.Select(id);
        vm.ManualId = "231";
        await vm.SaveManualPendingAsync();
        Assert.Equal("231", Assert.Single(vm.ManualPendingChoices).Target.Id);
        lab.Catalog.Detail = (key, _) => Task.FromResult(Work(key));
        await vm.OpenDetailsAsync(vm.ManualId);
        Assert.Equal("231", vm.DisplayedCandidateId);
        vm.Refresh();
        Assert.Equal("231", vm.DisplayedCandidateId);
        Assert.Null(vm.SelectedCandidateItem);
        Assert.False(vm.CanApply);
        vm.SelectForGame(null);
        Assert.Empty(vm.ManualPendingChoices);
        Assert.Empty(vm.ManualId);
        Assert.Null(vm.DisplayedCandidateId);
        vm.Select(id);
        Assert.Equal("231", Assert.Single(vm.ManualPendingChoices).Target.Id);
    }

    [Fact]
    public async Task RemovingSeveralGamesNeverPublishesAHalfClearedHistory()
    {
        var codec = new RecognitionReviewCodec();
        var initial = codec.Write([.. Enumerable.Range(1, 8).Select(i => new RecognitionReview(
            Guid.NewGuid(), i == 8 ? "keep" : i % 2 == 0 ? "a" : "b", "history",
            DateTimeOffset.UnixEpoch.AddSeconds(i), RecognitionReviewStatus.Stale, "old", null, []))]);
        await using var lab = new Lab(new MemoryStore { Bytes = initial });
        await lab.Init();
        await using var workspace = Workspace(lab);
        await using var vm = Vm(lab, workspace);
        var visible = new System.Collections.Concurrent.ConcurrentQueue<int>();
        lab.Reviews.Changed += () => visible.Enqueue(lab.Reviews.Snapshot.Length);
        lab.Store.Fail = true;
        await vm.ForgetRemovedAsync(["a", "b"]);
        Assert.Equal(8, vm.Reviews.Length);
        lab.Store.Fail = false;
        await vm.ForgetRemovedAsync(["a", "b", "b"]);
        Assert.Equal("keep", Assert.Single(vm.Reviews).GameId);
        Assert.Equal("keep", Assert.Single(codec.Read(new(lab.Store.Bytes, null))).GameId);
        Assert.DoesNotContain(visible, count => count is > 1 and < 8);
        Assert.InRange(lab.Store.Writes, 1, 2); // cleanup plus a possible initial migration
    }

    [Fact]
    public async Task EmbeddedReviewUsesNewestSuggestionRatherThanOldestStaleOne()
    {
        await using var lab = new Lab();
        await lab.Init();
        var old = await lab.Recognize();
        await lab.Library.UpdateAsync("a", new() { Name = "星空の航路 特別版" });
        await lab.Reviews.RefreshValidityAsync(default);
        var latest = await lab.Recognize();
        Assert.NotEqual(old, latest);
        await using var workspace = Workspace(lab);
        await using var vm = Vm(lab, workspace);
        vm.SelectForGame("a");
        Assert.Equal(latest, vm.SelectedId);
    }

    [Fact]
    public async Task StaleChosenCandidateIsRecheckedAndLaterPersonalEditsSurvive()
    {
        await using var lab = new Lab();
        await lab.Init();
        var old = await lab.Recognize();
        lab.Reader.Hash = new('b', 64);
        lab.Queue.MarkStale(old, "synthetic historical suggestion");
        await lab.Reviews.FlushAsync();
        Assert.Equal(RecognitionReviewStatus.Stale, Assert.Single(lab.Reviews.Snapshot).Status);
        await lab.Library.UpdateAsync("a", new() { Notes = "later personal note", Rating = 8, Favorite = true });
        await using var workspace = Workspace(lab);
        await workspace.InitializeAsync();
        await using var vm = Vm(lab, workspace);
        vm.Select(old);
        vm.SelectCandidate("200");
        Assert.False(vm.CanApply);
        Assert.True(vm.CanConfirmSelection);
        await vm.ConfirmSelectionAsync();
        Assert.True(vm.LastDecision?.IsCommitted);
        var entry = Assert.Single(lab.Library.Snapshot.Entries);
        Assert.Equal("200", entry.Metadata?.Id);
        Assert.Equal("later personal note", entry.Notes);
        Assert.Equal(8, entry.PersonalRating);
        Assert.True(entry.Favorite);
    }

    [Fact]
    public async Task RecheckNeverSubstitutesAnUnchosenCandidateWhenOldCandidateDisappears()
    {
        await using var lab = new Lab();
        await lab.Init();
        var old = await lab.Recognize();
        lab.Reader.Hash = new('c', 64);
        lab.Queue.MarkStale(old, "synthetic historical suggestion");
        await lab.Reviews.FlushAsync();
        await using var workspace = Workspace(lab);
        await workspace.InitializeAsync();
        await using var vm = Vm(lab, workspace);
        vm.Select(old);
        vm.SelectCandidate("200");
        lab.Catalog.Works = [Work("201")];
        await vm.ConfirmSelectionAsync();
        Assert.Null(Assert.Single(lab.Library.Snapshot.Entries).Metadata);
        Assert.False(vm.LastDecision?.IsCommitted ?? false);
    }

    [Fact]
    public async Task StableRefreshRetainsCardsAndIgnoreClearsRemoteDetails()
    {
        await using var lab = new Lab();
        await lab.Init();
        var id = await lab.Recognize();
        await using var workspace = Workspace(lab);
        await using var vm = Vm(lab, workspace);
        vm.Refresh();
        var cards = vm.Reviews;
        vm.Select(id);
        Assert.True(cards == vm.Reviews, "Refresh must retain the immutable review array itself.");
        var candidates = vm.Candidates;
        await vm.OpenDetailsAsync("200");
        vm.Refresh();
        Assert.Same(candidates, vm.Candidates);
        Assert.Contains("编号：200", vm.RemoteFacts);
        Assert.Contains("识别时关联", vm.LocalFacts);
        await vm.IgnoreAsync();
        Assert.False(vm.HasSelection);
        Assert.Empty(vm.Candidates);
        Assert.Null(vm.RemoteCoverKey);
        Assert.DoesNotContain("编号：200", vm.RemoteFacts);
    }

    [Fact]
    public async Task AmbiguousOfficialTitlesDoNotClaimUniqueCorrespondenceInTheUi()
    {
        await using var lab = new Lab();
        lab.Catalog.Works = [Work("200"), Work("201")];
        await lab.Init();
        var id = await lab.Recognize();
        var result = lab.Queue.RequireCurrentResult(id);
        Assert.Null(AutomaticRecognitionPolicy.Select(result));
        Assert.Contains(result.Candidates, c => c.Reason.Contains("完整官方标题唯一对应", StringComparison.Ordinal));
        await using var workspace = Workspace(lab);
        await using var vm = Vm(lab, workspace);
        vm.Select(id);
        Assert.Equal(2, vm.Candidates.Count);
        Assert.All(vm.Candidates, c => Assert.DoesNotContain("唯一对应", c.Summary));
        Assert.Null(Assert.Single(lab.Library.Snapshot.Entries).Metadata);
    }

    [Fact]
    public async Task LateDetailsAfterIgnoredSelectionCannotReappear()
    {
        await using var lab = new Lab();
        await lab.Init();
        var id = await lab.Recognize();
        await using var workspace = Workspace(lab);
        await using var vm = Vm(lab, workspace);
        vm.Select(id);
        var deferred = new TaskCompletionSource<TheOrder.Domain.WorkMetadata>();
        lab.Catalog.Detail = (_, _) => deferred.Task;
        var old = vm.OpenDetailsAsync("200");
        await vm.IgnoreAsync();
        deferred.SetResult(Work());
        await old;
        Assert.False(vm.HasSelection);
        Assert.DoesNotContain("编号：200", vm.RemoteFacts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidReviewUpdatesQueueCountsAndRevokesDecision(bool manual)
    {
        await using var lab = new Lab();
        await lab.Init();
        var id = await lab.Recognize();
        if (manual)
            Assert.True((await lab.Reviews.ManualLinkAsync("a", "200", default)).IsCommitted);
        else
        {
            await lab.Library.UpdateAsync("a", new() { Name = "changed title" });
            await lab.Reviews.RefreshValidityAsync(default);
        }
        Assert.Equal(0, lab.Queue.Progress.NeedsReview);
        Assert.Equal(1, lab.Queue.Progress.Stale);
        Assert.Equal(RecognitionReviewStatus.Stale, Assert.Single(lab.Reviews.Snapshot).Status);
        Assert.Throws<StaleLibraryRequestException>(() => lab.Queue.RequireCurrentResult(id));
    }

    [Fact]
    public async Task DetailLinksClearOnSelectionAndCredentialChangeAndIgnoreLateResponse()
    {
        await using var lab = new Lab();
        await lab.Init();
        var id = await lab.Recognize();
        await using var workspace = Workspace(lab);
        await using var vm = Vm(lab, workspace);
        vm.Select(id);
        lab.Catalog.Detail = (_, _) => Task.FromResult(Work() with { WebUrl = "https://vndb.org/v200" });
        await vm.OpenDetailsAsync("200");
        Assert.Collection(vm.RemoteLinks, l => Assert.Equal("KunGal", l.Title), l => Assert.Equal("VNDB", l.Title));
        await lab.Credentials.ClearAsync(default);
        vm.RefreshIfDirty();
        Assert.Empty(vm.RemoteLinks);
        var deferred = new TaskCompletionSource<TheOrder.Domain.WorkMetadata>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Catalog.Detail = (_, _) => deferred.Task;
        var pending = vm.OpenDetailsAsync("200");
        await vm.IgnoreAsync();
        deferred.SetResult(Work() with { WebUrl = "https://vndb.org/v200" });
        await pending;
        Assert.Empty(vm.RemoteLinks);
    }

    [Fact]
    public async Task EmbeddedReviewSelectionCannotLeakIntoAnotherGame()
    {
        await using var lab = new Lab();
        await lab.Init();
        var id = await lab.Recognize();
        await using var workspace = Workspace(lab);
        await using var vm = Vm(lab, workspace);
        vm.SelectForGame("a");
        Assert.True(vm.HasSelection);
        Assert.Equal("a", vm.SelectedGameId);
        var delayed = new TaskCompletionSource<TheOrder.Domain.WorkMetadata>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Catalog.Detail = (_, _) => delayed.Task;
        var old = vm.OpenDetailsAsync("200");
        vm.SelectForGame("other");
        Assert.False(vm.HasSelection);
        delayed.SetResult(Work() with { WebUrl = "https://vndb.org/v200" });
        await old;
        Assert.Empty(vm.RemoteLinks);
        Assert.Null(vm.RemoteCoverKey);
        vm.SelectForGame("a");
        Assert.True(vm.HasSelection);
        vm.SelectForGame(null);
        Assert.False(vm.HasSelection);
    }

    [Fact]
    public async Task AutomaticImportsRespectOfflineSetting()
    {
        await using var lab = new Lab();
        await lab.Init();
        await using var workspace = Workspace(lab);
        await using var vm = Vm(lab, workspace);
        vm.UseOnline = false;
        await vm.StartUnidentifiedAsync();
        await lab.Queue.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, lab.Catalog.DetailCalls);
        Assert.Null(lab.Library.Snapshot.Entries[0].Metadata);
    }
}
