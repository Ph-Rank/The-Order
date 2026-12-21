using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Infrastructure.Online;
using Xunit;

namespace TheOrder.Tests;

public sealed class SiteLibraryReadbackTests
{
    private static readonly string Token = new('b', 32);
    private static readonly string OtherToken = new('c', 32);
    private static readonly RatingAspects Aspects = new(8, 8, 8, 8, 8, 8, 8, 9);

    [Fact]
    public async Task BangumiAdvancesPastEmptyAndDuplicatePagesAndPreservesInaccessibleRows()
    {
        var offsets = new List<int>();
        using var h = new Harness((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/v0/users/demo/collections", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            var offset = int.Parse(request.RequestUri.Query.Split('=').Last());
            Assert.Contains("limit=50", request.RequestUri.Query);
            offsets.Add(offset);
            var page = offset switch { 0 => new[] { Bgm(1), Bgm(1) }, 50 => [], _ => [Bgm(2, type: 2)] };
            return Reply(new { total = 101, limit = 50, offset, data = page });
        }, [Local("a", "1"), Local("b", "3"), Local("anime", "2")]);
        await h.Connect(CollectionSite.Bangumi);
        var p = await h.Service.ReadAsync(CollectionSite.Bangumi, default);
        Assert.Equal(new[] { 0, 50, 100 }, offsets);
        Assert.Equal(2, p.RemoteCount);
        Assert.Equal(99, p.Unavailable);
        var both = Assert.Single(p.Rows, row => row.Match == SiteLibraryMatch.Both);
        Assert.True(both.Remote!.IsPrivate);
        Assert.Equal(3, both.Remote.Episodes);
        Assert.Equal("personal note", both.Remote.Notes);
        Assert.Equal("custom", both.Remote.Labels.Single().Name);
        Assert.NotNull(both.Remote.Updated);
        Assert.Contains(p.Rows, row => row.Match == SiteLibraryMatch.Unknown && row.Local[0].Id == "b");
        Assert.Contains(p.Rows, row => row.Match == SiteLibraryMatch.Conflict && row.Remote!.SubjectType == 2 &&
            row.Remote.StatusLabel == "看过");
    }

    [Fact]
    public async Task VndbReadsOwnPrivateLabelsRawVoteReleaseProgressAndAdvancesByWorkId()
    {
        var page = 0;
        using var h = new Harness(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/kana/ulist", request.RequestUri!.AbsolutePath);
            Assert.Equal("Token", request.Headers.Authorization!.Scheme);
            var query = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("u12", query.GetProperty("user").GetString());
            Assert.Equal("id", query.GetProperty("sort").GetString());
            Assert.Equal(100, query.GetProperty("results").GetInt32());
            Assert.Contains("releases.list_status", query.GetProperty("fields").GetString());
            if (++page == 1)
            {
                Assert.True(query.GetProperty("count").GetBoolean());
                Assert.False(query.TryGetProperty("filters", out _));
                return await Reply(new { count = 2, results = new[] { Vn("v9", 84), Vn("v9", 84) }, more = true });
            }
            Assert.Equal(new[] { "id", ">", "v9" },
                query.GetProperty("filters").EnumerateArray().Select(x => x.GetString()));
            return await Reply(new { results = new[] { Vn("v102", null) }, more = false });
        }, [Local("a", "v9", CollectionSite.Vndb) with { RatingAspects = Aspects }]);
        await h.Connect(CollectionSite.Vndb);
        var p = await h.Service.ReadAsync(CollectionSite.Vndb, default);
        Assert.Equal(2, page);
        var row = Assert.Single(p.Rows, x => x.Match == SiteLibraryMatch.Both);
        Assert.True(row.RatingDiffers);
        Assert.True(row.Remote!.ConflictingStatus);
        Assert.Null(row.Remote.Status);
        Assert.Equal(84, row.Remote.Rating);
        Assert.Equal(new[] { 1, 2, 22 }, row.Remote.Labels.Select(l => l.Id!.Value));
        Assert.Equal(new SiteLibraryRelease("r90", 2), Assert.Single(row.Remote.Releases));
        Assert.Equal("2025-01-02", row.Remote.Started);
        Assert.Null(row.Remote.Finished);
        Assert.NotNull(row.Remote.Added);
        Assert.Same(Aspects, row.Local[0].RatingAspects);
        Assert.Null(Assert.Single(p.Rows, x => x.Match == SiteLibraryMatch.RemoteOnly).Remote!.Rating);
    }

    [Theory]
    [InlineData(CollectionSite.Bangumi)]
    [InlineData(CollectionSite.Vndb)]
    public async Task CompleteEmptyLibraryRequiresSuccessfulReadAndReliableLocalId(CollectionSite site)
    {
        using var h = new Harness((_, _) => site == CollectionSite.Bangumi
            ? Reply(new { total = 0, offset = 0, limit = 50, data = System.Array.Empty<object>() })
            : Reply(new { count = 0, more = false, results = System.Array.Empty<object>() }),
            [Local("bound", site == CollectionSite.Vndb ? "v9" : "9", site), Local("unbound", null)]);
        await h.Connect(site);
        var p = await h.Service.ReadAsync(site, default);
        Assert.Equal(0, p.RemoteCount);
        Assert.Contains(p.Rows, x => x.Match == SiteLibraryMatch.LocalOnly && x.Local[0].Id == "bound");
        Assert.Contains(p.Rows, x => x.Match == SiteLibraryMatch.Unknown && x.Local[0].Id == "unbound");
    }

    [Theory]
    [InlineData(CollectionSite.Bangumi, 401, CollectionSyncFailure.Unauthorized)]
    [InlineData(CollectionSite.Bangumi, 429, CollectionSyncFailure.RateLimited)]
    [InlineData(CollectionSite.Vndb, 403, CollectionSyncFailure.MissingReadPermission)]
    [InlineData(CollectionSite.Vndb, 0, CollectionSyncFailure.Offline)]
    public async Task FailedSecondPageDoesNotYieldPartialPreview(CollectionSite site, int status,
        CollectionSyncFailure failure)
    {
        int page = 0;
        using var h = new Harness((_, _) =>
        {
            if (++page == 1)
                return site == CollectionSite.Bangumi ? Reply(new
                {
                    total = 51,
                    offset = 0,
                    limit = 50,
                    data = new[] { Bgm(9) }
                })
                               : Reply(new { count = 2, more = true, results = new[] { Vn("v9", 90) } });
            if (status == 0) throw new HttpRequestException();
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
        });
        await h.Connect(site);
        var error = await Assert.ThrowsAsync<CollectionSyncException>(() => h.Service.ReadAsync(site, default));
        Assert.Equal(failure, error.Failure);
        Assert.Equal(0, h.Library.Snapshots);
        if (status == 401) Assert.False(h.Bangumi.Access.Capture().Authorized);
    }

    [Theory]
    [InlineData(CollectionSite.Bangumi, false)]
    [InlineData(CollectionSite.Vndb, false)]
    [InlineData(CollectionSite.Bangumi, true)]
    [InlineData(CollectionSite.Vndb, true)]
    public async Task LatePrivatePagesAreDiscardedAfterCancelOrAccountReplacement(CollectionSite site, bool replace)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new Harness(async (_, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return site == CollectionSite.Bangumi ? await Reply(new
            {
                total = 1,
                offset = 0,
                limit = 50,
                data = new[] { Bgm(9) }
            })
                : await Reply(new { count = 1, more = false, results = new[] { Vn("v9", 84) } });
        });
        using var stop = new CancellationTokenSource();
        await h.Connect(site);
        var pending = h.Service.ReadAsync(site, stop.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (replace)
                await h.Connect(site, OtherToken).WaitAsync(TimeSpan.FromSeconds(5));
            else stop.Cancel();
        }
        finally
        {
            release.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, h.Library.Snapshots);
        if (replace) Assert.Equal("other", (await h.Service.ReadAsync(site, default)).Account);
    }

    [Theory]
    [InlineData(CollectionSite.Bangumi)]
    [InlineData(CollectionSite.Vndb)]
    public async Task SignOutInvalidatesOpenPreview(CollectionSite site)
    {
        using var h = new Harness((_, _) => site == CollectionSite.Bangumi ? Reply(new
        {
            total = 1,
            offset = 0,
            limit = 50,
            data = new[] { Bgm(9) }
        })
            : Reply(new { count = 1, more = false, results = new[] { Vn("v9", 80) } }));
        await h.Connect(site);
        var p = await h.Service.ReadAsync(site, default);
        if (site == CollectionSite.Bangumi)
            await h.Bangumi.ClearAsync(default);
        else await h.Vndb.ClearAsync(default);
        Assert.True(p.AuthorizationChanged.IsCancellationRequested);
    }

    [Fact]
    public async Task WriteOnlyTokenCannotFallBackToPublicList()
    {
        using var h = new Harness((_, _) => throw new InvalidOperationException("Unexpected list request"),
            writeOnly: true);
        await h.Connect(CollectionSite.Vndb);
        var ex = await Assert.ThrowsAsync<CollectionSyncException>(() =>
            h.Service.ReadAsync(CollectionSite.Vndb, default));
        Assert.Equal(CollectionSyncFailure.MissingReadPermission, ex.Failure);
        Assert.NotNull(h.Vndb.ConnectedAccount);
    }

    [Theory]
    [InlineData(CollectionSite.Bangumi)]
    [InlineData(CollectionSite.Vndb)]
    public async Task DisagreeingDuplicatesAreRejected(CollectionSite site)
    {
        using var h = new Harness((_, _) => site == CollectionSite.Bangumi
            ? Reply(new { total = 2, limit = 50, offset = 0, data = new[] { Bgm(1), Bgm(1, score: 5) } })
            : Reply(new { count = 2, more = false, results = new[] { Vn("v9", 84), Vn("v9", 85) } }));
        await h.Connect(site);
        Assert.Equal(CollectionSyncFailure.LibraryChanged,
            (await Assert.ThrowsAsync<CollectionSyncException>(() => h.Service.ReadAsync(site, default))).Failure);
    }

    [Fact]
    public void OnlyUniqueSiteIdentityMatchesAndConfirmedBindingWinsOverCatalogEvidence()
    {
        var inferred = Local("inferred", null) with { Metadata = Work("v9") };
        var manual = Local("manual", "v9", CollectionSite.Vndb) with { Metadata = Work("v88") };
        var nameOnly = Local("name", null) with { Name = "Ｓａｍｅ" };
        var remote = new SiteLibraryRecords([Record("v9", 80), Record("v88", null),
            Record("v3", null) with { Title = "Same" },
            Record("v4", null) with { Title = "Same" }], 0);
        var rows = SiteLibraryReadback.Compare(CollectionSite.Vndb, [inferred, manual, nameOnly], remote);
        Assert.Equal("manual", Assert.Single(rows, r => r.Match == SiteLibraryMatch.Both).Local.Single().Id);
        Assert.Contains(rows, r => r.Match == SiteLibraryMatch.Conflict && r.Local.Single().Id == "inferred");
        Assert.Equal(2, rows.Count(r => r.Match == SiteLibraryMatch.Conflict && r.Local.Single().Id == "name"));
        Assert.Equal("v88", Assert.Single(rows, r => r.Match == SiteLibraryMatch.RemoteOnly).Remote!.WorkId);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(0d, null, true)]
    [InlineData(8.4, 84, false)]
    [InlineData(8.4, 80, true)]
    public void RawLocalAndRemoteRatingStayDistinct(double? score, int? remote, bool differs)
    {
        var entry = Local("mine", "v9", CollectionSite.Vndb) with { PersonalRating = score };
        var rows = SiteLibraryReadback.Compare(CollectionSite.Vndb, [entry], new([Record("v9", remote)], 0));
        Assert.Equal(differs, rows.Single().RatingDiffers);
        Assert.Same(entry, rows.Single().Local.Single());
        var aspects = entry with { RatingAspects = Aspects, PersonalRating = Aspects.Average };
        Assert.False(SiteLibraryReadback.Compare(CollectionSite.Vndb, [aspects], new([Record("v9", 80)], 0))
            .Single().RatingDiffers);
    }

    private static SiteLibraryRecord Record(string id, int? vote) => new(id, id, "", 4, vote, "completed", []);

    private static object Bgm(int id, int score = 9, int type = 4) => new
    {
        subject_id = id,
        subject_type = type,
        type = 2,
        rate = score,
        tags = new[] { "custom" },
        @private = true,
        comment = "personal note",
        ep_status = 3,
        vol_status = 0,
        updated_at = "2025-01-03T18:04:43+08:00",
        subject = new { id, type, name = "Original", name_cn = "Demo" }
    };

    private static object Vn(string id, int? vote) => new
    {
        id,
        vote,
        vn = new { title = "Demo", alttitle = "Original" },
        labels = new[]
        {
            new { id = 1, label = "Playing" },
            new { id = 2, label = "Finished" },
            new { id = 22, label = "Private" }
        },
        releases = new[] { new { id = "r90", list_status = 2 } },
        started = "2025-01-02",
        finished = (string?)null,
        notes = "demo",
        added = 1700000000,
        lastmod = 1700000100,
        voted = (long?)null
    };

    private static WorkMetadata Work(string id) =>
        new("vndb:" + id, "Source", "", [], null, null, null, null, "", null, null, [], [], [], [],
        [new("vndb", id, "https://vndb.org/" + id)], null, null, "");

    private static LibraryEntry Local(string id, string? work, CollectionSite site = CollectionSite.Bangumi) =>
        new LibraryEntry(id, id, false, null, [], null, "playing", null, false, [], [], "", 0, 0,
            [], "", null, null, null, new(false, null))
        { CollectionBindings = site == CollectionSite.Bangumi ? new(Bangumi: work) : new(Vndb: work) };

    private static Task<HttpResponseMessage> Reply(object model) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(model)
        });

    private sealed class Harness : HttpMessageHandler
    {
        private readonly HttpClient http;
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle;
        private readonly bool writeOnly;

        public TestLibrary Library { get; }
        public BangumiAuthorization Bangumi { get; }
        public VndbAuthorization Vndb { get; }
        public SiteLibraryReadback Service { get; }

        public Harness(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle,
            ImmutableArray<LibraryEntry> entries = default, bool writeOnly = false)
        {
            this.handle = handle;
            this.writeOnly = writeOnly;
            http = new(this, false);
            Library = new(entries.IsDefault ? [] : entries);
            Bangumi = new(new Credentials(), new BangumiAccountProvider(http), new());
            Vndb = new(new Credentials(), new VndbAccountProvider(http));
            Service = new(Bangumi, Vndb, new SiteLibraryReader(http), Library.ReadSnapshot);
        }

        public async Task Connect(CollectionSite site, string? token = null)
        {
            if (site == CollectionSite.Bangumi)
                await Bangumi.SaveAsync(token ?? Token, default);
            else await Vndb.SaveAsync(token ?? Token, default);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellation)
        {
            var other = request.Headers.Authorization!.Parameter == OtherToken;
            return request.RequestUri!.AbsolutePath switch
            {
                "/v0/me" => Reply(new { id = other ? 13 : 12, username = other ? "other" : "demo" }),
                "/kana/authinfo" => Reply(new
                {
                    id = other ? "u13" : "u12",
                    username = other ? "other" : "demo",
                    permissions = new[] { writeOnly ? "listwrite" : "listread" }
                }),
                _ => handle(request, cancellation)
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) http.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class Credentials : IBangumiCredentialStore, IVndbCredentialStore
    {
        private string? token;
        private VndbCredential? saved;

        public Task<string?> ReadAsync(CancellationToken cancellation) => Task.FromResult(token);

        public Task SaveAsync(string value, CancellationToken cancellation)
        {
            token = value;
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken cancellation)
        {
            token = null;
            return Task.CompletedTask;
        }

        Task<VndbCredential?> IVndbCredentialStore.ReadAsync(CancellationToken cancellation) => Task.FromResult(saved);

        public Task SaveAsync(VndbCredential? value, CancellationToken cancellation)
        {
            saved = value;
            return Task.CompletedTask;
        }
    }

    private sealed class TestLibrary(ImmutableArray<LibraryEntry> entries)
    {
        public int Snapshots { get; private set; }

        public LibrarySnapshot ReadSnapshot(CancellationToken cancellation)
        {
            Snapshots++;
            cancellation.ThrowIfCancellationRequested();
            return new(entries, LibraryRecovery.Main);
        }
    }
}
