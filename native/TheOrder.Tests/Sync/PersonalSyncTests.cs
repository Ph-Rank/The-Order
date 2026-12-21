using System.Collections.Immutable;
using System.Text.Json;
using TheOrder.Application;
using TheOrder.Domain;
using Xunit;
using static TheOrder.Tests.RecognitionBoundaryTests;

namespace TheOrder.Tests;

public sealed class PersonalSyncTests
{
    internal sealed class Store : IPersonalSyncStore
    {
        public readonly Dictionary<string, byte[]> Data = new(StringComparer.Ordinal);
        public int Saves, FailAt;
        public Func<CancellationToken, Task>? BeforeLoad;
        public Action<AccountSyncState>? AfterSave;

        public async Task<AccountSyncState?> LoadAsync(string account, string client, CancellationToken c)
        {
            if (BeforeLoad is { } callback) await callback(c);
            c.ThrowIfCancellationRequested();
            return Data.TryGetValue(account + ":" + client, out var bytes)
                ? JsonSerializer.Deserialize<AccountSyncState>(bytes)
                : null;
        }

        public Task SaveAsync(AccountSyncState state, CancellationToken c)
        {
            c.ThrowIfCancellationRequested();
            if (++Saves == FailAt) throw new OnlineException(OnlineFailure.CredentialStorage);
            Data[state.AccountId + ":" + state.ClientId] = JsonSerializer.SerializeToUtf8Bytes(state);
            AfterSave?.Invoke(state);
            return Task.CompletedTask;
        }
    }

    internal sealed class Local : IPersonalSyncLibrary
    {
        public ImmutableArray<LibraryEntry> Entries = [Entry("合成作品",
            Path.Combine(Path.GetTempPath(), "the-order-synthetic-install")) with {
            Metadata = Work(), Notes = "private synthetic note", PersonalRating = 8.5, Categories = ["个人分类"],
                CustomTags = ["个人标签"] }];
        public int Changes, Added;
        public LibrarySnapshot? Current;

        public LibrarySnapshot ReadSnapshot(CancellationToken c)
        {
            c.ThrowIfCancellationRequested();
            return Current ?? new(Entries, LibraryRecovery.Main);
        }

        public Task ApplyStatesAsync((GameDetails Expected, string Status)[] updates, CancellationToken c)
        {
            c.ThrowIfCancellationRequested();
            var changed = Entries;
            foreach (var (expected, status) in updates)
            {
                var actual = changed.Single(x => x.Id == expected.Id);
                if (actual.Status != expected.Entry.Status || actual.Metadata?.Id != expected.Metadata?.Id)
                    throw new StaleLibraryRequestException();
                changed = changed.Replace(actual, actual with { Status = status });
            }
            Entries = changed;
            Changes++;
            return Task.CompletedTask;
        }

        public Task<GameDetails> DetailsAsync(string entryId, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var entry = Entries.Single(item => item.Id == entryId);
            return Task.FromResult(new GameDetails(entry, default));
        }

        public Task RepairAssociationAsync(GameDetails details, string oldId, WorkMetadata canonical, bool confirmed,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var entry = Entries.Single(item => item.Id == details.Entry.Id);
            if (entry.Metadata?.Id != oldId) throw new StaleLibraryRequestException();
            if (Entries.Any(item => item.Id != entry.Id && item.Metadata?.Id == canonical.Id))
                throw new InvalidDataException("已有作品使用目标编号。");
            Entries = Entries.Replace(entry, entry with { Metadata = canonical });
            return Task.CompletedTask;
        }

        public Task AddWishlistAsync(WorkMetadata work, CancellationToken c)
        {
            c.ThrowIfCancellationRequested();
            var entry = Entry(work.Title) with { Id = "wishlist-" + work.Id, Metadata = work };
            Entries = Entries.Add(entry);
            Added++;
            return Task.CompletedTask;
        }
    }

    internal sealed class Catalog : IOnlineCatalog, ICatalogSyncIdentities
    {
        public bool Merged;
        public readonly HashSet<string> Unavailable = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Redirects = new(StringComparer.Ordinal);

        public Task<ImmutableArray<string>> ConfirmWorkIdsAsync(ImmutableArray<string> ids,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult<ImmutableArray<string>>(Merged
                ? []
                : [.. ids.Where(id => !Unavailable.Contains(id) && !Redirects.ContainsKey(id))]);
        }

        public Task<WorkMetadata> DetailsAsync(string id, bool refresh, CancellationToken c) =>
            Task.FromResult(Work(Merged
            ? "999"
            : Redirects.GetValueOrDefault(id) ?? id));

        public Task<OnlinePage> SearchAsync(string q, string? cursor, CancellationToken c) =>
            Task.FromResult(new OnlinePage([], null));

        public Task TestConnectionAsync(CancellationToken c) => Task.CompletedTask;

        public void ClearCache() { }
    }

    internal sealed class Remote : INextMoePersonalApi
    {
        public ImmutableArray<CloudPlaytime> Times = [];
        public ImmutableArray<CloudWorkState> States = [];
        public ImmutableArray<CloudRating> Ratings = [];
        public ImmutableArray<CloudFolder> Folders = [new("10", "合成收藏夹", "42", 0, "2026-10-11T00:00:00Z")];
        public readonly Dictionary<string, ImmutableArray<string>> Members = new() { ["10"] = [] };
        public int Reads, RatingReads, Writes, Deletes, Creates;
        public bool LoseResponse, Partial, TruncateReceipt;
        public Func<CancellationToken, Task>? BeforeWrite;
        public Func<string?, CloudPage<CloudPlaytime>>? TimePages;
        public readonly List<string?> TimeCursors = [];
        public readonly List<string> Keys = [];
        public readonly List<PersonalWrite[]> Bodies = [];
        private readonly Dictionary<string, ImmutableArray<PersonalWriteResult>> receipts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CloudFolder> creations = new(StringComparer.Ordinal);

        public Task<CloudPage<CloudPlaytime>> PlaytimesAsync(string? cursor, CancellationToken c)
        {
            Reads++;
            TimeCursors.Add(cursor);
            return Task.FromResult(TimePages?.Invoke(cursor) ?? new CloudPage<CloudPlaytime>(Times, null, false));
        }

        public Task<CloudPage<CloudWorkState>> StatesAsync(string? cursor, CancellationToken c)
        {
            Reads++;
            return Task.FromResult(new CloudPage<CloudWorkState>(States, null, false));
        }

        public Task<CloudPage<CloudRating>> RatingsAsync(string? cursor, CancellationToken c)
        {
            Reads++;
            RatingReads++;
            return Task.FromResult(new CloudPage<CloudRating>(Ratings, null, false));
        }

        public Task<CloudPage<CloudFolder>> FoldersAsync(string? cursor, CancellationToken c)
        {
            Reads++;
            return Task.FromResult(new CloudPage<CloudFolder>(Folders, null, false));
        }

        public Task<CloudPage<string>> FolderItemsAsync(string id, string? cursor, CancellationToken c)
        {
            Reads++;
            return Task.FromResult(new CloudPage<string>(Members[id], null, false));
        }

        public async Task<ImmutableArray<PersonalWriteResult>> WriteAsync(PersonalSyncKind kind,
            string? folder, ImmutableArray<PersonalWrite> items, string key, CancellationToken c)
        {
            if (BeforeWrite is { } callback) await callback(c);
            c.ThrowIfCancellationRequested();
            Keys.Add(key);
            Bodies.Add([.. items]);
            if (receipts.TryGetValue(key, out var receipt)) return receipt;
            Writes++;
            var output = ImmutableArray.CreateBuilder<PersonalWriteResult>();
            int index = 0;
            foreach (var item in items)
            {
                bool success = !Partial || index++ == 0;
                if (success)
                {
                    if (kind == PersonalSyncKind.Playtime)
                        Times = [.. Times.Where(x => x.WorkId != item.WorkId), new(item.WorkId, item.Minutes!.Value)];
                    else if (kind == PersonalSyncKind.State)
                        States = [.. States.Where(x => x.WorkId != item.WorkId),
                            new(item.WorkId, item.State!, item.Completion, "2026-10-11T10:00:00Z")];
                    else if (kind == PersonalSyncKind.Folder)
                        Members[folder!] = [.. Members[folder!].Append(item.WorkId).Distinct(StringComparer.Ordinal)];
                    else throw new InvalidOperationException("Ratings must not be written.");
                }
                output.Add(new(item.WorkId, success, success ? 200 : 422, success ? null : "synthetic-invalid"));
            }
            receipts[key] = output.ToImmutable();
            if (LoseResponse) throw new OnlineException(OnlineFailure.Timeout);
            return TruncateReceipt ? [] : receipts[key];
        }

        public Task<CloudFolder> CreateFolderAsync(string name, string key, CancellationToken c)
        {
            if (!creations.TryGetValue(key, out var folder))
            {
                Creates++;
                folder = new((20 + Creates).ToString(), name, "42", 0, "2026-10-11T10:00:00Z");
                creations[key] = folder;
                Folders = Folders.Add(folder);
                Members.Add(folder.Id, []);
            }
            if (LoseResponse) throw new OnlineException(OnlineFailure.Timeout);
            return Task.FromResult(folder);
        }

        public Task DeleteFolderItemAsync(string folder, string work, CancellationToken c)
        {
            c.ThrowIfCancellationRequested();
            Deletes++;
            Members[folder] = [.. Members[folder].Where(x => x != work)];
            return Task.CompletedTask;
        }
    }

    internal sealed class Fixture
    {
        public readonly NextMoeAuthTests.Fixture Identity = new();
        public readonly Store Storage = new();
        public readonly Local Library = new();
        public readonly Remote Cloud = new();
        public readonly Catalog Metadata = new();
        public readonly PersonalSyncCoordinator Sync;

        public Fixture() => Sync = new(Identity.Auth, Cloud, Storage, Library, Metadata, Identity.Time);

        public Task Login() => Identity.Auth.SignInAsync(default);
        public Task<AccountSyncState> State() => Sync.CurrentAsync(default);

        public async Task<PersonalSyncResult> Apply(PersonalSyncSettings settings)
        {
            var preview = await Sync.PreviewAsync(settings, default);
            return await Sync.ApplyAsync(preview, PersonalSyncCoordinator.DefaultChoices(preview),
                false, null, default);
        }
    }

    [Fact]
    public async Task CancellationAfterOneImportPageDoesNotClaimTheSecondPageOrAdvanceTheCursor()
    {
        var f = new Fixture();
        await f.Login();
        var seed = f.Library.Entries.Single();
        var ids = Enumerable.Range(200, 101).Select(x => x.ToString()).ToArray();
        f.Library.Entries = [.. ids.Select(id => seed with { Id = "work-" + id, Metadata = Work(id) })];
        f.Cloud.TimePages = cursor => cursor is null
            ? new([.. ids.Take(100).Select(id => new CloudPlaytime(id, 80))], "next", true)
            : new([new(ids.Last(), 95)], "last", false);
        var preview = await f.Sync.PreviewAsync(new(Playtime: PersonalSyncDirection.Import), default);
        using var stop = new CancellationTokenSource();
        f.Storage.AfterSave = state =>
        {
            if (state.Imported.Length != 0) stop.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Sync.ApplyAsync(preview,
            PersonalSyncCoordinator.DefaultChoices(preview), false, null, stop.Token));
        var state = await f.State();
        Assert.Equal(ids.Take(100), state.Imported.Select(value => value.WorkId));
        Assert.Null(state.PlaytimeCursor);
        Assert.Null(state.LastSuccess);
        Assert.Equal(0, f.Cloud.Writes);
    }

    [Fact]
    public async Task ImportPagesCheckpointAcceptedFactsTogetherAndLeaveUserEditsAlone()
    {
        var f = new Fixture();
        await f.Login();
        var seed = f.Library.Entries.Single() with { Status = "playing" };
        var ids = Enumerable.Range(200, 100).Select(x => x.ToString()).ToArray();
        f.Library.Entries = [.. ids.Select(id => seed with { Id = "work-" + id, Metadata = Work(id) })];
        f.Cloud.Times = [.. ids.Select(id => new CloudPlaytime(id, 80))];
        f.Cloud.States = [.. ids.Select(id => new CloudWorkState(id, "done", "main", "2026-10-11T01:00:00Z"))];
        f.Cloud.Ratings = [.. ids.Select(id => new CloudRating(id, 7, "2026-10-12T01:00:00Z"))];
        var preview = await f.Sync
            .PreviewAsync(new(PersonalSyncDirection.Import, PersonalSyncDirection.Import, ReadRatings: true), default);
        var choices = PersonalSyncCoordinator.DefaultChoices(preview);
        var timeRows = preview.Rows.Where(row => row.Kind == PersonalSyncKind.Playtime).ToArray();
        Assert.Equal(ids.Length, timeRows.Length);
        Assert.All(timeRows, row => Assert.Equal(f.Identity.Time.Now.ToString("o"), row.Import?.FetchedAt));

        var result = await f.Sync.ApplyAsync(preview, choices, false, null, default);
        Assert.Equal(3, f.Storage.Saves); // settings, page, success
        Assert.Equal(1, f.Library.Changes);
        Assert.Equal(300, result.Completed);
        Assert.Equal(0, f.Cloud.Writes);
        var state = await f.State();
        Assert.Equal(100, state.Imported.Length);
        Assert.All(state.Imported, value =>
        {
            Assert.Equal(7, value.Rating);
            Assert.Equal(80, value.Minutes);
            Assert.Equal("done", value.State);
            Assert.Equal("main", value.Completion);
            Assert.Equal("2026-10-12T01:00:00Z", value.FetchedAt);
        });
        Assert.All(f.Library.Entries, entry =>
        {
            Assert.Equal("completed", entry.Status);
            Assert.Equal(seed.PersonalRating, entry.PersonalRating);
            Assert.Equal(seed.Sessions, entry.Sessions);
        });
    }

    [Fact]
    public async Task TruncatedWriteReceiptKeepsIntentAndRetriesOnlyTheOriginalKey()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries.Single() with { TotalPlaySeconds = 125 }];
        f.Cloud.TruncateReceipt = true;
        var failure = await Assert.ThrowsAsync<OnlineException>(() =>
            f.Apply(new(Playtime: PersonalSyncDirection.Upload)));
        Assert.Equal(OnlineFailure.InvalidResponse, failure.Failure);
        var pending = Assert.Single((await f.State()).Pending);
        Assert.Equal(2, Assert.Single(pending.Items).Minutes);
        Assert.Equal(1, (await f.Sync.RetryPendingAsync(default)).Completed);
        Assert.Empty((await f.State()).Pending);
        Assert.Equal([pending.Id, pending.Id], f.Cloud.Keys);
        Assert.Equal(1, f.Cloud.Writes);
    }

    [Fact]
    public async Task LoginAloneAndOffPreviewNeverReadOrWritePersonalData()
    {
        var f = new Fixture();
        await f.Login();
        var state = await f.State();
        Assert.Equal(new PersonalSyncSettings(PersonalSyncDirection.Bidirectional,
            PersonalSyncDirection.Bidirectional, PersonalSyncDirection.Bidirectional,
            Automatic: true), state.Settings);
        var preview = await f.Sync.PreviewAsync(new(), default);
        Assert.Empty(preview.Rows);
        Assert.Equal(0, f.Cloud.Reads);
        Assert.Equal(0, f.Cloud.Writes);
        Assert.Equal(0, f.Library.Changes);
        Assert.Null(await f.Sync.AutomaticAsync(default));
    }

    [Fact]
    public async Task ChangingCallerChoicesDuringRecheckCannotTurnImportIntoUpload()
    {
        var f = new Fixture();
        await f.Login();
        f.Cloud.Times = [new("200", 30)];
        var preview = await f.Sync.PreviewAsync(new(Playtime: PersonalSyncDirection.Bidirectional), default);
        var row = Assert.Single(preview.Rows);
        var choices = new Dictionary<string, PersonalSyncChoice> { [row.Id] = PersonalSyncChoice.Import };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Storage.BeforeLoad = async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        var applying = f.Sync.ApplyAsync(preview, choices, false, null, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        choices[row.Id] = PersonalSyncChoice.Upload;
        release.SetResult();
        Assert.Equal(1, (await applying).Completed);
        Assert.Equal(0, f.Cloud.Writes);
        Assert.Equal(30L, Assert.Single((await f.State()).Imported).Minutes);
    }

    [Fact]
    public async Task AutomaticSyncWritesVerifiedWorksAndKeepsUnavailableOnesRetryable()
    {
        var f = new Fixture();
        await f.Login();
        var entry = f.Library.Entries.Single() with { TotalPlaySeconds = 125 };
        f.Library.Entries = [entry, entry with
        {
            Id = "unavailable",
            Name = "待核对作品",
            Metadata = Work("201"),
            TotalPlaySeconds = 245
        }];
        f.Metadata.Unavailable.Add("201");

        var first = await f.Sync.AutomaticAsync(default);
        Assert.NotNull(first);
        Assert.Equal(1, first.Completed);
        Assert.Contains("待核对作品", first.AssociationWarning);
        Assert.Equal("200", Assert.Single(Assert.Single(f.Cloud.Bodies)).WorkId);
        Assert.Equal("200", Assert.Single((await f.State()).Works).WorkId);

        f.Metadata.Unavailable.Clear();
        f.Identity.Time.Now += TimeSpan.FromMinutes(6);
        var retry = await f.Sync.AutomaticAsync(default);
        Assert.NotNull(retry);
        Assert.Null(retry.AssociationWarning);
        Assert.Equal("201", Assert.Single(f.Cloud.Bodies[1]).WorkId);
        Assert.Equal(2, (await f.State()).Works.Length);
    }

    [Fact]
    public async Task OfficialMergeUpdatesAnAlreadySyncedWorkAndRechecksTheCanonicalCloudRecords()
    {
        var f = new Fixture();
        await f.Login();
        var entry = f.Library.Entries.Single() with { TotalPlaySeconds = 120 };
        f.Library.Entries = [entry];
        f.Metadata.Redirects.Add("200", "412");
        f.Cloud.Times = [new("412", 2)];
        f.Cloud.Members["10"] = ["412"];
        await f.Storage.SaveAsync((await f.State()) with
        {
            Works = [new(entry.Id, "200", 120, 2, 2, "planned", null, null, [], Clock)],
            Imported = [new("200", Rating: 8)],
            Folders = [new("10", "local-fixture", "合成收藏夹", ["200"], ["200"], Authorized: true)]
        }, default);

        var result = Assert.IsType<PersonalSyncResult>(await f.Sync.AutomaticAsync(default));
        Assert.Contains("已更新 1 部作品", result.Message);
        Assert.Null(result.AssociationWarning);
        Assert.True(result.Completed >= 1);
        Assert.Equal("412", Assert.Single(f.Library.Entries).Metadata!.Id);
        var persisted = await f.State();
        Assert.Null(persisted.CatalogRedirect);
        var checkpoint = Assert.Single(persisted.Works);
        Assert.Equal("412", checkpoint.WorkId);
        Assert.Equal(2, checkpoint.AgreedMinutes);
        var folder = Assert.Single(persisted.Folders);
        Assert.Equal(new[] { "412" }, folder.Members);
        Assert.Equal(new[] { "412" }, folder.CloudBaseline);
        Assert.Equal(8, Assert.Single(persisted.Imported).Rating);
        Assert.Equal(0, f.Cloud.Writes);
        Assert.Equal(0, f.Cloud.Deletes);
    }

    [Fact]
    public async Task OfficialMergeRetriesPreviouslyUnwrittenPlaytimeAgainstTheNewWork()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries.Single() with { TotalPlaySeconds = 125 }];
        f.Metadata.Redirects.Add("200", "47");

        var result = Assert.IsType<PersonalSyncResult>(await f.Sync.AutomaticAsync(default));
        Assert.Equal(1, result.Completed);
        Assert.Empty(result.AssociationIssues);
        Assert.Equal(new PersonalWrite("47", 2), Assert.Single(Assert.Single(f.Cloud.Bodies)));
        Assert.Equal("47", Assert.Single((await f.State()).Works).WorkId);
    }

    [Fact]
    public async Task ConvergingMergesLeaveBothLocalWorksForReview()
    {
        var f = new Fixture();
        await f.Login();
        var first = f.Library.Entries.Single() with { TotalPlaySeconds = 125 };
        f.Library.Entries = [first, first with { Id = "another", Metadata = Work("201") }];
        f.Metadata.Redirects.Add("200", "47");
        f.Metadata.Redirects.Add("201", "47");

        var result = Assert.IsType<PersonalSyncResult>(await f.Sync.AutomaticAsync(default));
        Assert.Equal(2, result.AssociationIssues.Length);
        Assert.All(result.AssociationIssues, issue => Assert.Equal("47", issue.SuggestedId));
        Assert.Equal(new[] { "200", "201" }, f.Library.Entries.Select(entry => entry.Metadata!.Id));
        Assert.Empty(f.Cloud.Bodies);
        Assert.Null((await f.State()).CatalogRedirect);
    }

    [Fact]
    public async Task InterruptedLocalMergeFinishesItsBaselineMigrationOnRestart()
    {
        var f = new Fixture();
        await f.Login();
        var entry = f.Library.Entries.Single();
        var fence = await f.Identity.Auth.AuthContext.CaptureAsync(default);
        await f.Storage.SaveAsync((await f.State()) with { Imported = [new("200", Rating: 8)] }, default);
        f.Storage.FailAt = f.Storage.Saves + 2;

        var first = await f.Sync.RepairCollectionMergeAsync(entry.Id, "200", "47", fence, default);
        Assert.Null(first.UpdatedId);
        Assert.NotNull(first.Error);
        Assert.Equal("47", Assert.Single(f.Library.Entries).Metadata!.Id);
        Assert.NotNull((await f.State()).CatalogRedirect);

        var restarted = new PersonalSyncCoordinator(f.Identity.Auth, f.Cloud, f.Storage, f.Library,
            f.Metadata, f.Identity.Time);
        await restarted.AutomaticAsync(default);
        var final = await restarted.CurrentAsync(default);
        Assert.Null(final.CatalogRedirect);
        Assert.Equal("47", Assert.Single(final.Imported).WorkId);
    }

    [Fact]
    public async Task SkipOfUnavailableCloudFolderMemberDoesNotTreatItAsALocalRemoval()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries.Single() with { TotalPlaySeconds = 125 }];
        f.Cloud.Members["10"] = ["201"];
        f.Metadata.Unavailable.Add("201");
        await f.Storage.SaveAsync((await f.State()) with
        {
            Folders = [new("10", "local-fixture", "合成收藏夹", [], [], Authorized: true)]
        }, default);

        var partial = await f.Sync.AutomaticAsync(default);
        Assert.NotNull(partial);
        Assert.Contains("201", partial.AssociationWarning);
        Assert.Empty(Assert.Single((await f.State()).Folders).CloudBaseline);
        Assert.Equal(0, f.Library.Added);

        f.Metadata.Unavailable.Clear();
        f.Identity.Time.Now += TimeSpan.FromMinutes(6);
        await f.Sync.AutomaticAsync(default);
        Assert.Equal(1, f.Library.Added);
        Assert.Contains("201", Assert.Single((await f.State()).Folders).Members);
        Assert.Equal(0, f.Cloud.Deletes);
    }

    [Fact]
    public async Task ImportMinutesPreservesSessionsInstallationsAndPersonalRating()
    {
        var f = new Fixture();
        await f.Login();
        var before = f.Library.Entries.Single();
        f.Cloud.Times = [new("200", 123)];
        var preview = await f.Sync.PreviewAsync(new(Playtime: PersonalSyncDirection.Import), default);
        Assert.Equal(0, f.Storage.Saves);
        Assert.Equal(0, f.Cloud.Writes);
        var result = await f.Sync.ApplyAsync(preview, PersonalSyncCoordinator.DefaultChoices(preview),
            false, null, default);
        Assert.Equal(1, result.Completed);
        Assert.Equal(before, f.Library.Entries.Single());
        Assert.Equal(123, (await f.State()).Imported.Single().Minutes);
        Assert.Empty(f.Library.Entries.Single().Sessions);
        Assert.Equal(0, f.Cloud.Writes);
        await f.Apply(new(Playtime: PersonalSyncDirection.Import));
        Assert.Equal(123, (await f.State()).Imported.Single().Minutes);
    }

    [Fact]
    public async Task UploadUsesAbsoluteFloorMinutesAndRepeatedSyncDoesNotAdd()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries[0] with { TotalPlaySeconds = 125 }];
        await f.Apply(new(Playtime: PersonalSyncDirection.Upload));
        Assert.Equal(2, f.Cloud.Times.Single().Minutes);
        Assert.Equal(5, (await f.State()).Works.Single().CarriedSeconds);
        await f.Apply(new(Playtime: PersonalSyncDirection.Upload));
        Assert.Equal(1, f.Cloud.Writes);
        Assert.Equal(2, f.Cloud.Times.Single().Minutes);
        Assert.DoesNotContain("private synthetic note", JsonSerializer.Serialize(f.Cloud.Bodies));
        Assert.DoesNotContain("Installations", JsonSerializer.Serialize(f.Cloud.Bodies));
    }

    [Fact]
    public async Task SmallerOrReducedCloudValuesNeverReplaceLargerLocalHistory()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries[0] with { TotalPlaySeconds = 600 }];
        f.Cloud.Times = [new("200", 2)];
        await f.Apply(new(Playtime: PersonalSyncDirection.Import));
        Assert.Equal(600, f.Library.Entries.Single().TotalPlaySeconds);
        f.Cloud.Times = [new("200", 1)];
        var preview = await f.Sync.PreviewAsync(new(Playtime: PersonalSyncDirection.Bidirectional), default);
        Assert.True(preview.Rows.Single().Conflict);
        Assert.Equal(PersonalSyncChoice.Skip, PersonalSyncCoordinator.DefaultChoices(preview).Single().Value);
    }

    [Fact]
    public async Task TwoNonzeroInitialTotalsConflictRatherThanAdd()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries[0] with { TotalPlaySeconds = 600 }];
        f.Cloud.Times = [new("200", 20)];
        var preview = await f.Sync.PreviewAsync(new(Playtime: PersonalSyncDirection.Bidirectional), default);
        Assert.True(preview.Rows.Single().Conflict);
        await f.Sync.ApplyAsync(preview, PersonalSyncCoordinator.DefaultChoices(preview), false, null, default);
        Assert.Equal(0, f.Cloud.Writes);
        Assert.Equal(20, f.Cloud.Times.Single().Minutes);
    }

    [Fact]
    public async Task StateImportKeepsInstallationAndUploadPreservesCompletion()
    {
        var f = new Fixture();
        await f.Login();
        f.Cloud.States = [new("200", "done", "main", "2026-10-11T01:00:00Z")];
        var before = f.Library.Entries.Single();
        await f.Apply(new(State: PersonalSyncDirection.Import));
        Assert.Equal("completed", f.Library.Entries.Single().Status);
        Assert.Equal(before.Installations, f.Library.Entries.Single().Installations);
        Assert.Equal(before.Notes, f.Library.Entries.Single().Notes);
        f.Library.Entries = [f.Library.Entries[0] with { Status = "paused" }];
        await f.Apply(new(State: PersonalSyncDirection.Upload));
        Assert.Equal("on_hold", f.Cloud.States.Single().State);
        Assert.Equal("main", f.Cloud.States.Single().Completion);
    }

    [Theory]
    [InlineData("wish", "wish")]
    [InlineData("playing", "doing")]
    [InlineData("completed", "done")]
    [InlineData("paused", "on_hold")]
    [InlineData("dropped", "dropped")]
    public void StateVocabularyIsExplicit(string local, string cloud)
    {
        Assert.Equal(cloud, PersonalSyncPlanning.CloudStatus(local));
        Assert.Equal(local, PersonalSyncPlanning.LocalStatus(cloud));
    }

    [Fact]
    public async Task WishCompletionRemovalIsExplicitConflict()
    {
        var f = new Fixture();
        await f.Login();
        f.Cloud.States = [new("200", "done", "all", "2026-10-11T01:00:00Z")];
        f.Library.Entries = [f.Library.Entries[0] with { Status = "wish" }];
        var preview = await f.Sync.PreviewAsync(new(State: PersonalSyncDirection.Upload), default);
        Assert.True(preview.Rows.Single().Conflict);
        Assert.Null(preview.Rows.Single().Upload!.Completion);
        await f.Sync.ApplyAsync(preview, PersonalSyncCoordinator.DefaultChoices(preview), false, null, default);
        Assert.Equal("all", f.Cloud.States.Single().Completion);
        Assert.Equal(0, f.Cloud.Writes);
    }

    [Fact]
    public async Task RemoteOnlyStateChangeImportsInsteadOfRevertingToLocal()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries[0] with { Status = "playing" }];
        await f.Apply(new(State: PersonalSyncDirection.Upload));
        f.Cloud.States = [new("200", "done", "one_route", "2026-10-11T02:00:00Z")];
        await f.Apply(new(State: PersonalSyncDirection.Bidirectional));
        Assert.Equal("completed", f.Library.Entries.Single().Status);
        Assert.Equal(1, f.Cloud.Writes);
    }

    [Fact]
    public async Task SimultaneousChangesConflictAndStalePreviewCannotWrite()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries[0] with { Status = "playing" }];
        await f.Apply(new(State: PersonalSyncDirection.Upload));
        f.Library.Entries = [f.Library.Entries[0] with { Status = "paused" }];
        f.Cloud.States = [new("200", "done", "main", "2026-10-11T03:00:00Z")];
        var preview = await f.Sync.PreviewAsync(new(State: PersonalSyncDirection.Bidirectional), default);
        Assert.True(preview.Rows.Single().Conflict);
        var choice = new Dictionary<string, PersonalSyncChoice>
        {
            [preview.Rows.Single().Id] = PersonalSyncChoice.Import
        };
        f.Cloud.States = [new("200", "dropped", null, "2026-10-11T04:00:00Z")];
        await Assert.ThrowsAsync<OnlineException>(() => f.Sync.ApplyAsync(preview, choice, false, null, default));
        Assert.Equal(1, f.Cloud.Writes);
        Assert.Equal("paused", f.Library.Entries.Single().Status);
    }

    [Fact]
    public async Task RatingIsIndependentReadOnlyAndPreservesDecimalsAndZero()
    {
        var f = new Fixture();
        await f.Login();
        f.Cloud.Ratings = [new("200", 9, "2026-10-11T01:00:00Z")];
        await f.Apply(new(ReadRatings: true));
        Assert.Equal(8.5, f.Library.Entries.Single().PersonalRating);
        Assert.Equal(9, (await f.State()).Imported.Single().Rating);
        f.Library.Entries = [f.Library.Entries[0] with { PersonalRating = 0 }];
        await f.Apply(new(ReadRatings: true));
        Assert.Equal(0, f.Library.Entries.Single().PersonalRating);
        Assert.Equal(0, f.Cloud.Writes);
    }

    [Fact]
    public async Task TwoFoldersImportTheSameNewWorkOnceAndKeepBothMemberships()
    {
        var f = new Fixture();
        await f.Login();
        var first = f.Cloud.Folders.Single();
        f.Cloud.Folders = [first, first with { Id = "11" }];
        foreach (var folder in f.Cloud.Folders)
        {
            f.Cloud.Members[folder.Id] = ["201"];
            await f.Sync.MapFolderAsync(folder, [], default);
        }

        var result = await f.Apply(new(Folders: PersonalSyncDirection.Import));

        Assert.Equal(2, result.Completed);
        Assert.Equal(1, f.Library.Added);
        Assert.Single(f.Library.Entries, e => e.Metadata?.Id == "201");
        var state = await f.State();
        Assert.Equal(2, state.Folders.Length);
        Assert.All(state.Folders, folder => Assert.Equal("201", Assert.Single(folder.Members)));
        Assert.Empty((await f.Sync.PreviewAsync(state.Settings, default)).Rows);
    }

    [Fact]
    public async Task DuplicateBindingsAreSkippedWithoutBlockingUnrelatedFolderMembers()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = f.Library.Entries.Add(f.Library.Entries.Single() with { Id = "duplicate" });
        f.Cloud.Members["10"] = ["200", "201"];
        await f.Sync.MapFolderAsync(f.Cloud.Folders.Single(), [], default);
        var preview = await f.Sync.PreviewAsync(new(Folders: PersonalSyncDirection.Import), default);

        var result = await f.Sync.ApplyAsync(preview, PersonalSyncCoordinator.DefaultChoices(preview),
            false, null, default);

        Assert.Equal(1, result.Completed);
        Assert.True(result.Conflicts > 0);
        Assert.Equal("201", Assert.Single(Assert.Single((await f.State()).Folders).Members));
        Assert.Equal(1, f.Library.Added);
        Assert.Equal(0, f.Cloud.Writes + f.Cloud.Deletes);
    }

    [Fact]
    public async Task FolderRemovalRechecksTheOwnerAfterSavingSettings()
    {
        var f = new Fixture();
        await f.Login();
        var folder = Assert.Single(f.Cloud.Folders);
        f.Cloud.Members[folder.Id] = ["200"];
        await f.Sync.MapFolderAsync(folder, ["200"], default);
        await f.Apply(new(Folders: PersonalSyncDirection.Import));
        await f.Sync.MapFolderAsync(folder, [], default);
        var preview = await f.Sync.PreviewAsync(new(Folders: PersonalSyncDirection.Bidirectional), default);
        var selected = new Dictionary<string, PersonalSyncChoice>
        {
            [Assert.Single(preview.Rows).Id] = PersonalSyncChoice.Upload
        };
        f.Storage.AfterSave = _ => f.Library.Entries = [f.Library.Entries.Single() with
        {
            CollectionBindings = new(NextMoe: "201")
        }];

        var error = await Assert.ThrowsAsync<OnlineException>(() =>
            f.Sync.ApplyAsync(preview, selected, true, null, default));

        Assert.Equal(OnlineFailure.Conflict, error.Failure);
        Assert.Equal(0, f.Cloud.Deletes);
        Assert.Equal("200", Assert.Single(f.Cloud.Members[folder.Id]));
    }

    [Fact]
    public async Task FolderImportAddsConfirmedWishlistWithoutChangingLocalCategories()
    {
        var f = new Fixture();
        await f.Login();
        f.Cloud.Members["10"] = ["200", "201"];
        await f.Sync.MapFolderAsync(f.Cloud.Folders.Single(), [], default);
        var preview = await f.Sync.PreviewAsync(new(Folders: PersonalSyncDirection.Import), default);
        Assert.Equal(0, f.Library.Added);
        await f.Sync.ApplyAsync(preview, PersonalSyncCoordinator.DefaultChoices(preview), false, null, default);
        Assert.Equal(1, f.Library.Added);
        Assert.Empty(f.Library.Entries.Single(x => x.Metadata?.Id == "201").Installations);
        Assert.Equal("个人分类", f.Library.Entries.Single(x => x.Metadata?.Id == "200").Categories.Single());
        Assert.Equal(new[] { "200", "201" }, (await f.State()).Folders.Single().Members.Order().ToArray());
        Assert.Equal(0, f.Cloud.Deletes);
    }

    [Fact]
    public async Task FolderDeletionsRequireChoicesAndNeverDeleteBookshelf()
    {
        var f = new Fixture();
        await f.Login();
        await f.Sync.MapFolderAsync(f.Cloud.Folders.Single(), ["200"], default);
        await f.Apply(new(Folders: PersonalSyncDirection.Upload));
        Assert.Contains("200", f.Cloud.Members["10"]);
        f.Cloud.Members["10"] = [];
        var preview = await f.Sync.PreviewAsync(new(Folders: PersonalSyncDirection.Bidirectional), default);
        Assert.True(preview.Rows.Single().Conflict);
        Assert.True(preview.Rows.Single().DeleteLocalMembership);
        await f.Sync.ApplyAsync(preview, new Dictionary<string, PersonalSyncChoice>
        {
            [preview.Rows.Single().Id] = PersonalSyncChoice.Import
        }, false, null, default);
        Assert.Empty((await f.State()).Folders.Single().Members);
        Assert.Single(f.Library.Entries);
        Assert.Equal(0, f.Cloud.Deletes);
    }

    [Fact]
    public async Task CloudMemberDeletionNeedsDedicatedConfirmation()
    {
        var f = new Fixture();
        await f.Login();
        f.Cloud.Members["10"] = ["200"];
        await f.Sync.MapFolderAsync(f.Cloud.Folders.Single(), ["200"], default);
        await f.Apply(new(Folders: PersonalSyncDirection.Import));
        await f.Sync.MapFolderAsync(f.Cloud.Folders.Single(), [], default);
        var preview = await f.Sync.PreviewAsync(new(Folders: PersonalSyncDirection.Bidirectional), default);
        var choices = new Dictionary<string, PersonalSyncChoice>
        {
            [preview.Rows.Single().Id] = PersonalSyncChoice.Upload
        };
        await Assert.ThrowsAsync<OnlineException>(() => f.Sync.ApplyAsync(preview, choices, false, null, default));
        Assert.Equal(0, f.Cloud.Deletes);
        await f.Sync.ApplyAsync(preview, choices, true, null, default);
        Assert.Equal(1, f.Cloud.Deletes);
        Assert.Single(f.Library.Entries);
    }

    [Fact]
    public async Task BatchPartialSuccessOnlyCheckpointsSuccessfulItems()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries[0] with { TotalPlaySeconds = 600 }, Entry("合成第二作") with
        {
            Id = "b",
            Metadata = Work("201"),
            TotalPlaySeconds = 1200
        }];
        f.Cloud.Partial = true;
        var result = await f.Apply(new(Playtime: PersonalSyncDirection.Upload));
        Assert.Equal(1, result.Completed);
        Assert.Equal(1, result.Failed);
        Assert.Single((await f.State()).Works);
        Assert.Single(f.Cloud.Times);
        Assert.Null((await f.State()).LastSuccess);
    }

    [Fact]
    public async Task LostPostResponseSurvivesRestartAndRetriesSameIdempotencyKey()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries[0] with { TotalPlaySeconds = 600 }];
        f.Cloud.LoseResponse = true;
        await Assert.ThrowsAsync<OnlineException>(() => f.Apply(new(Playtime: PersonalSyncDirection.Upload)));
        Assert.Single((await f.State()).Pending);
        Assert.Equal(10, f.Cloud.Times.Single().Minutes);
        f.Cloud.LoseResponse = false;
        var restarted = new PersonalSyncCoordinator(f.Identity.Auth, f.Cloud, f.Storage, f.Library,
            f.Metadata, f.Identity.Time);
        var result = await restarted.RetryPendingAsync(default);
        Assert.Equal(1, result.Completed);
        Assert.Empty((await f.State()).Pending);
        Assert.Equal(f.Cloud.Keys[0], f.Cloud.Keys[1]);
        Assert.Equal(1, f.Cloud.Writes);
        Assert.Equal(10, f.Cloud.Times.Single().Minutes);
    }

    [Fact]
    public async Task JournalWriteFailurePreventsRemoteWrite()
    {
        var f = new Fixture();
        await f.Login();
        f.Storage.FailAt = 2;
        await Assert.ThrowsAsync<OnlineException>(() => f.Apply(new(Playtime: PersonalSyncDirection.Upload)));
        Assert.Equal(0, f.Cloud.Writes);
        Assert.Equal(0, f.Library.Changes);
    }

    [Fact]
    public async Task ExplicitCollectionTargetOwnsTimeRatingsAndFolderMembership()
    {
        var f = new Fixture();
        await f.Login();
        var entry = f.Library.Entries.Single() with
        {
            CollectionBindings = new(NextMoe: "201"),
            TotalPlaySeconds = 600
        };
        f.Library.Entries = [entry];
        f.Cloud.Ratings = [new("200", 4, "old"), new("201", 9, "now")];
        await f.Apply(new(Playtime: PersonalSyncDirection.Upload));
        Assert.Equal("201", Assert.Single(f.Cloud.Times).WorkId);
        Assert.Equal("201", Assert.Single((await f.State()).Works).WorkId);
        await f.Sync.ImportRatingsAsync(default);
        var facts = Assert.Single((await f.State()).Imported);
        Assert.Equal(("201", 9), (facts.WorkId, facts.Rating));
        Assert.Equal(entry.PersonalRating, f.Library.Entries.Single().PersonalRating);
        await f.Sync.MapFolderAsync(f.Cloud.Folders.Single(), ["201"], default);
        await f.Apply(new(Folders: PersonalSyncDirection.Upload));
        Assert.Equal(new[] { "201" }, f.Cloud.Members["10"].ToArray());
    }

    [Fact]
    public async Task RebindingDuringAWriteCannotAcknowledgeItsValueForAnotherWork()
    {
        var f = new Fixture();
        await f.Login();
        var entry = f.Library.Entries.Single() with { TotalPlaySeconds = 600 };
        f.Library.Entries = [entry];
        f.Cloud.BeforeWrite = _ =>
        {
            f.Library.Entries = [entry with { Metadata = Work("201") }];
            return Task.CompletedTask;
        };
        await f.Apply(new(Playtime: PersonalSyncDirection.Upload));
        Assert.Equal("200", Assert.Single(f.Cloud.Times).WorkId);
        Assert.DoesNotContain((await f.State()).Works, checkpoint => checkpoint.WorkId == "201");
    }

    [Fact]
    public async Task SkippedRemoteAdditionRemainsAnAdditionAfterOtherRowsAndRestart()
    {
        var f = new Fixture();
        await f.Login();
        await f.Sync.MapFolderAsync(f.Cloud.Folders.Single(), ["200"], default);
        f.Cloud.Members["10"] = ["201"];
        var settings = new PersonalSyncSettings(Folders: PersonalSyncDirection.Bidirectional);
        var preview = await f.Sync.PreviewAsync(settings, default);
        await f.Sync.ApplyAsync(preview, new Dictionary<string, PersonalSyncChoice>
        {
            ["folder:10:200"] = PersonalSyncChoice.Upload
        }, false, null, default);
        var restarted = new PersonalSyncCoordinator(f.Identity.Auth, f.Cloud, f.Storage, f.Library,
            f.Metadata, f.Identity.Time);
        var next = Assert.Single((await restarted.PreviewAsync(settings, default)).Rows);
        Assert.Equal("201", next.WorkId);
        Assert.False(next.DeleteCloud);
        Assert.False(next.Conflict);
        Assert.Equal(0, f.Cloud.Deletes);
    }

    [Fact]
    public async Task LostResponseCannotReplayForAReplacementLocalEntry()
    {
        var f = new Fixture();
        await f.Login();
        var entry = f.Library.Entries.Single() with { TotalPlaySeconds = 600 };
        f.Library.Entries = [entry];
        f.Cloud.LoseResponse = true;
        await Assert.ThrowsAsync<OnlineException>(() => f.Apply(new(Playtime: PersonalSyncDirection.Upload)));
        f.Cloud.LoseResponse = false;
        f.Library.Entries = [entry with { Id = "replacement", TotalPlaySeconds = 0 }];
        var restarted = new PersonalSyncCoordinator(f.Identity.Auth, f.Cloud, f.Storage, f.Library,
            f.Metadata, f.Identity.Time);
        var error = await Assert.ThrowsAsync<OnlineException>(() => restarted.RetryPendingAsync(default));
        Assert.Equal(OnlineFailure.Conflict, error.Failure);
        Assert.Single(f.Cloud.Keys);
        Assert.Single((await f.State()).Pending);
    }

    [Fact]
    public async Task RebindingDuringJournalSaveStopsTheUnsentWrite()
    {
        var f = new Fixture();
        await f.Login();
        var entry = f.Library.Entries.Single() with { TotalPlaySeconds = 600 };
        f.Library.Entries = [entry];
        f.Storage.AfterSave = saved =>
        {
            if (saved.Pending.Length != 0)
                f.Library.Entries = [entry with { CollectionBindings = new(NextMoe: "201") }];
        };
        var error = await Assert.ThrowsAsync<OnlineException>(() =>
            f.Apply(new(Playtime: PersonalSyncDirection.Upload)));
        Assert.Equal(OnlineFailure.Conflict, error.Failure);
        Assert.Empty(f.Cloud.Keys);
        Assert.Empty((await f.State()).Pending);
    }

    [Fact]
    public async Task LegacyUnknownWriteCanBeReviewedWithoutResendingOrLosingLocalTime()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries.Single() with { TotalPlaySeconds = 600 }];
        f.Cloud.LoseResponse = true;
        await Assert.ThrowsAsync<OnlineException>(() => f.Apply(new(Playtime: PersonalSyncDirection.Upload)));
        var state = await f.State();
        await f.Storage.SaveAsync(state with
        {
            Pending = [Assert.Single(state.Pending) with { Origins = null }],
            Settings = new()
        }, default);
        var restarted = new PersonalSyncCoordinator(f.Identity.Auth, f.Cloud, f.Storage, f.Library,
            f.Metadata, f.Identity.Time);
        var error = await Assert.ThrowsAsync<OnlineException>(() => restarted.RetryPendingAsync(default));
        Assert.Equal(OnlineFailure.Conflict, error.Failure);
        Assert.Single((await f.State()).Pending);
        var reads = f.Cloud.TimeCursors.Count;
        await restarted.ReviewPendingAsync(default);
        Assert.Equal(reads + 1, f.Cloud.TimeCursors.Count);
        Assert.Empty((await f.State()).Pending);
        Assert.Single(f.Cloud.Keys);
        Assert.Equal(600, f.Library.Entries.Single().TotalPlaySeconds);
    }

    [Fact]
    public async Task ChangesDuringNetworkWaitRemainOutsideAcknowledgedCheckpoint()
    {
        var f = new Fixture();
        await f.Login();
        f.Library.Entries = [f.Library.Entries[0] with { TotalPlaySeconds = 600 }];
        f.Cloud.BeforeWrite = _ =>
        {
            f.Library.Entries = [f.Library.Entries[0] with { TotalPlaySeconds = 1200 }];
            return Task.CompletedTask;
        };
        await f.Apply(new(Playtime: PersonalSyncDirection.Upload));
        Assert.Equal(10, f.Cloud.Times.Single().Minutes);
        Assert.Equal(600, (await f.State()).Works.Single().LocalSeconds);
        Assert.Equal(1200, f.Library.Entries.Single().TotalPlaySeconds);
    }

    [Fact]
    public async Task OnlyTheIssuedPreviewCanAuthorizeWrites()
    {
        var f = new Fixture();
        await f.Login();
        var plan = await f.Sync.PreviewAsync(new(Playtime: PersonalSyncDirection.Upload), default);
        var choices = PersonalSyncCoordinator.DefaultChoices(plan);
        var row = Assert.Single(plan.Rows);
        var changed = plan with { Rows = [row with { Upload = new(row.WorkId, Minutes: 9999) }] };
        var error = await Assert.ThrowsAsync<OnlineException>(() =>
            f.Sync.ApplyAsync(changed, choices, false, null, default));
        Assert.Equal(OnlineFailure.Conflict, error.Failure);
        Assert.Equal(0, f.Cloud.Writes);
        await f.Sync.ApplyAsync(plan, choices, false, null, default);
        Assert.Equal(1, f.Cloud.Writes);
        await Assert.ThrowsAsync<OnlineException>(() => f.Sync.ApplyAsync(plan, choices, false, null, default));
        Assert.Equal(1, f.Cloud.Writes);
    }

    [Fact]
    public async Task AccountSwitchInvalidatesPreviewAndKeepsSeparateCheckpoints()
    {
        var f = new Fixture();
        await f.Login();
        var preview = await f.Sync.PreviewAsync(new(Playtime: PersonalSyncDirection.Upload), default);
        f.Identity.Protocol.Account = "99";
        await f.Identity.Auth.SignInAsync(default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Sync.ApplyAsync(preview, PersonalSyncCoordinator.DefaultChoices(preview), false, null, default));
        Assert.Equal("99", (await f.State()).AccountId);
        Assert.Empty((await f.State()).Works);
        Assert.Equal(0, f.Cloud.Writes);
    }

    [Fact]
    public async Task MergedOrAmbiguousIdentityCannotBecomeCloudWrite()
    {
        var f = new Fixture();
        await f.Login();
        f.Metadata.Merged = true;
        await Assert.ThrowsAsync<OnlineException>(() => f.Apply(new(Playtime: PersonalSyncDirection.Upload)));
        Assert.Equal(0, f.Cloud.Writes);
        f.Metadata.Merged = false;
        f.Library.Entries = f.Library.Entries.Add(f.Library.Entries[0] with { Id = "duplicate" });
        var preview = await f.Sync.PreviewAsync(new(Playtime: PersonalSyncDirection.Upload), default);
        Assert.All(preview.Rows, row => Assert.True(row.Conflict));
        Assert.All(PersonalSyncCoordinator.DefaultChoices(preview),
            choice => Assert.Equal(PersonalSyncChoice.Skip, choice.Value));
    }

    [Fact]
    public async Task CancelPreviewApplyDoesNotChangeAnyData()
    {
        var f = new Fixture();
        await f.Login();
        var preview = await f.Sync.PreviewAsync(new(Playtime: PersonalSyncDirection.Upload), default);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Sync.ApplyAsync(preview, PersonalSyncCoordinator.DefaultChoices(preview), false, null, stop.Token));
        Assert.Equal(0, f.Cloud.Writes);
        Assert.Equal(0, f.Storage.Saves);
    }

    [Fact]
    public async Task FolderCreateTimeoutReusesIntentAndDoesNotCreateDuplicateFolder()
    {
        var f = new Fixture();
        await f.Login();
        f.Cloud.LoseResponse = true;
        await Assert.ThrowsAsync<OnlineException>(() => f.Sync.CreateMappedFolderAsync("合成新收藏夹", ["200"], default));
        Assert.Single((await f.State()).FolderCreations!);
        f.Cloud.LoseResponse = false;
        await f.Sync.RetryPendingAsync(default);
        Assert.Equal(1, f.Cloud.Creates);
        Assert.Empty((await f.State()).FolderCreations!);
        Assert.Single((await f.State()).Folders);
    }

    [Fact]
    public async Task CursorIsOpaqueAndRepeatedCursorCannotLoop()
    {
        int reads = 0;
        var result = await NextMoePersonalSnapshot.ReadAllAsync<int>((cursor, _) =>
        {
            reads++;
            return Task.FromResult(cursor is null
                ? new CloudPage<int>([1], "cur_opaque.abc", true)
                : new CloudPage<int>([2], null, false));
        }, 1000, default);
        Assert.Equal(new[] { 1, 2 }, result.Items);
        Assert.Equal("cur_opaque.abc", result.Cursor);
        Assert.Equal(2, reads);
        await Assert.ThrowsAsync<OnlineException>(() => NextMoePersonalSnapshot
            .ReadAllAsync<int>((_, _) => Task.FromResult(new CloudPage<int>([1], "cur_same", true)), 1000, default));
    }

    [Fact]
    public void OnlyNewConfirmedSessionsPermitIncrementAndCarrySeconds()
    {
        var at = DateTimeOffset.Parse("2026-10-11T10:00:00Z");
        var basis = new SyncWorkCheckpoint("a", "200", 60, 100, 100, "planned", null, null, [], at.ToString("o"), 5);
        var native = new NativeSession(1, "a", "i", at.AddSeconds(1), at.AddSeconds(1), at.AddSeconds(57),
            at.AddSeconds(57), 55 * NativeSession.TicksPerSecond,
            SessionLifecycle.Completed, SessionReason.ExitConfirmed, false, 1, Guid.NewGuid(), new(0, null), null);
        var local = Entry() with
        {
            Metadata = Work(),
            TotalPlaySeconds = 115,
            Sessions = [native.Project(Guid.NewGuid().ToString("D"))]
        };
        var row = PersonalSyncPlanning.Time(local, 100, basis, null, PersonalSyncDirection.Bidirectional);
        Assert.False(row.Conflict);
        Assert.Equal(101, row.Upload!.Minutes);
        var unproven = local with { Sessions = [local.Sessions[0] with { Native = null }] };
        Assert.True(PersonalSyncPlanning.Time(unproven, 100, basis, null,
            PersonalSyncDirection.Bidirectional).Conflict);
        var imported = local with
        {
            Sessions = [local.Sessions[0] with { Native = native with { Reason = SessionReason.ImportedSnapshot } }]
        };
        Assert.Null(PersonalSyncPlanning.IndependentSeconds(imported, basis));
    }
}
