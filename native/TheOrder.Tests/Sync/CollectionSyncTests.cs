using System.Net;
using System.Text;
using System.Text.Json;
using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Infrastructure.Online;
using TheOrder.Presentation;
using Xunit;

namespace TheOrder.Tests;

public sealed class CollectionSyncTests
{
    private static readonly string Token = new('b', 32);
    private static readonly string OtherToken = new('c', 32);

    [Theory]
    [InlineData("playing", 1, 3)]
    [InlineData("completed", 2, 2)]
    [InlineData("paused", 3, 4)]
    [InlineData("dropped", 4, 5)]
    [InlineData("wish", 5, 1)]
    public void MapsTheFiveStatusesAndRatingScales(string state, int vndbLabel, int bangumiType)
    {
        var entry = Entry() with { Status = state, PersonalRating = 8.25 };
        Assert.Equal(new(CollectionSite.Vndb, "v103", vndbLabel, 83),
            CollectionUpdate.From(entry, CollectionSite.Vndb));
        Assert.Equal(new(CollectionSite.Bangumi, "102", bangumiType, 8),
            CollectionUpdate.From(entry, CollectionSite.Bangumi));
        Assert.Equal(new(CollectionSite.NextMoe, "101", bangumiType, 8),
            CollectionUpdate.From(entry, CollectionSite.NextMoe));
    }

    [Fact]
    public void EightDimensionalRatingsRoundTheMeanBeforeConvertingPlatformScale()
    {
        var aspects = new RatingAspects(8, 9, 7, 8, 10, 8, 9, 9);
        var entry = Entry() with { PersonalRating = aspects.Average, RatingAspects = aspects };
        Assert.Equal(8.5, entry.PersonalRating);
        Assert.Equal(new(CollectionSite.Vndb, "v103", 1, 90), CollectionUpdate.From(entry, CollectionSite.Vndb));
        Assert.Equal(new(CollectionSite.Bangumi, "102", 3, 9), CollectionUpdate.From(entry, CollectionSite.Bangumi));
        var nextMoe = CollectionUpdate.From(entry, CollectionSite.NextMoe)!;
        Assert.Equal(9, nextMoe.Rating);
        Assert.Equal(aspects, nextMoe.AspectScores);
        var updated = entry with { RatingAspects = aspects with { Art = 9, Story = 8 } };
        Assert.Equal(new(CollectionSite.NextMoe, "101", 3, null), nextMoe.RetainCurrentFields(updated));
        Assert.Null(CollectionUpdate.From(entry, CollectionSite.NextMoe, CollectionFields.Status)!.AspectScores);
    }

    [Fact]
    public void EveryAttainableEightAspectMeanKeepsItsExactLocalValueAndRoundsOnlyForUpload()
    {
        for (int total = 8; total <= 80; total++)
        {
            var points = total - 8;
            int Next()
            {
                var extra = Math.Min(9, points);
                points -= extra;
                return 1 + extra;
            }
            var scores = new RatingAspects(Next(), Next(), Next(), Next(), Next(), Next(), Next(), Next());
            var entry = Entry() with { RatingAspects = scores, PersonalRating = scores.Average };
            Assert.True(scores.IsValid);
            Assert.Equal(total / 8d, scores.Average);
            var rounded = (total + 4) / 8;
            Assert.Equal(rounded, CollectionUpdate.From(entry, CollectionSite.Bangumi)!.Rating);
            Assert.Equal(rounded * 10, CollectionUpdate.From(entry, CollectionSite.Vndb)!.Rating);
            var kun = CollectionUpdate.From(entry, CollectionSite.NextMoe)!;
            Assert.Equal(rounded, kun.Rating);
            Assert.Equal(scores, kun.AspectScores);
        }
    }

    [Fact]
    public void UnsetFieldsAndInconsistentReferencesCannotOverwriteRemoteData()
    {
        var entry = Entry();
        Assert.Null(CollectionUpdate.From(entry with { Status = "planned", PersonalRating = 0 }, CollectionSite.Vndb));
        Assert.Null(CollectionUpdate.From(entry with
        {
            Metadata = entry.Metadata! with
            {
                References = [new("vndb", "v103", "https://vndb.org/v111")]
            }
        }, CollectionSite.Vndb));
        Assert.Null(CollectionUpdate.From(entry with
        {
            Metadata = entry.Metadata! with
            {
                References = [.. entry.Metadata.References, new("vndb", "v110", null)]
            }
        }, CollectionSite.Vndb));
        Assert.Null(CollectionUpdate.From(entry with
        {
            Metadata = entry.Metadata! with
            {
                References = [new("bangumi", "102", "https://bgm.tv/subject/113")]
            }
        }, CollectionSite.Bangumi));
        var ratingOnly = CollectionUpdate.From(entry with { Status = "planned", PersonalRating = 6.4 },
            CollectionSite.Vndb);
        Assert.Equal(new(CollectionSite.Vndb, "v103", null, 64), ratingOnly);
    }

    [Theory]
    [InlineData("v60562", "r139142", "r143963")]
    [InlineData("v26523", "r117658", "r130155")]
    [InlineData("v23740", "r100185", "r133601")]
    public void VndbUsesTheWorkIdWhenNextMoeAlsoListsIndividualReleases(string workId, string release1, string release2)
    {
        var entry = Entry();
        var metadata = entry.Metadata! with
        {
            References = [new("vndb", release1, "https://vndb.org/" + release1),
                new("vndb", workId, "https://vndb.org/" + workId), new("vndb", release2, null)]
        };
        Assert.Equal(workId, CollectionIdentity.Resolve(entry with { Metadata = metadata }, CollectionSite.Vndb));
        Assert.Null(CollectionIdentity.Resolve(entry with
        {
            Metadata = metadata with
            {
                References = [new("vndb", release1, "https://vndb.org/" + release1)]
            }
        }, CollectionSite.Vndb));
    }

    [Fact]
    public void VndbAcceptsExactWorkLinksAndExplicitSourceLayers()
    {
        var entry = Entry();
        var baseWork = entry.Metadata! with { References = [new("bangumi", "102", "https://bgm.tv/subject/102")] };
        var direct = baseWork with { Id = "vndb:v103", References = [new("vndb", "v103", "https://vndb.org/v103")] };
        var layer = new MetadataSourceLayer("vndb", "v103", direct, ["description"], false);
        Assert.Equal("v103", CollectionIdentity.Resolve(entry with { Metadata = direct }, CollectionSite.Vndb));
        Assert.Equal("v103", CollectionIdentity.Resolve(entry with
        {
            MetadataMix = new(null, [layer])
        }, CollectionSite.Vndb));
        Assert.Equal("v103", CollectionIdentity.Resolve(entry with
        {
            MetadataMix = new(baseWork, [layer])
        }, CollectionSite.Vndb));
        Assert.Equal("v103", CollectionIdentity.Resolve(entry with
        {
            Metadata = baseWork with
            {
                References = [new("vndb", "https://vndb.org/v103/", "https://vndb.org/v103/")]
            }
        }, CollectionSite.Vndb));
        Assert.Null(CollectionIdentity.Resolve(entry with
        {
            MetadataMix = new(baseWork with
            {
                References = [new("vndb", "v104", null)]
            }, [layer])
        }, CollectionSite.Vndb));
    }

    [Fact]
    public void BangumiWritesAnExplicitGameSourceAndRejectsConflictingCatalogNumber()
    {
        var entry = Entry();
        var catalog = entry.Metadata! with { References = [new("vndb", "v103", "https://vndb.org/v103")] };
        var direct = catalog with
        {
            Id = "bangumi:46874",
            References = [new("bangumi", "46874", "https://bgm.tv/subject/46874")]
        };
        var layer = new MetadataSourceLayer("bangumi", "46874", direct, ["description"], true);

        Assert.Equal("46874", CollectionIdentity.Resolve(entry with
        {
            MetadataMix = new(catalog, [layer])
        }, CollectionSite.Bangumi));
        Assert.Equal("46874", CollectionIdentity.Resolve(entry with { Metadata = direct }, CollectionSite.Bangumi));
        Assert.Null(CollectionIdentity.Resolve(entry with
        {
            MetadataMix = new(catalog with
            {
                References = [new("bangumi", "102", "https://bgm.tv/subject/102")]
            }, [layer])
        }, CollectionSite.Bangumi));
    }

    [Theory]
    [InlineData(CollectionSite.Vndb, 84, 2)]
    [InlineData(CollectionSite.Bangumi, 8, 2)]
    [InlineData(CollectionSite.NextMoe, 8, 2)]
    public void ConfirmedEditsAndQueuedWritesRetainOnlyRequestedCurrentFields(CollectionSite site,
        int score, int status)
    {
        var entry = Entry() with { Status = "completed", PersonalRating = 8.4 };
        var rating = CollectionUpdate.From(entry, site, CollectionFields.Rating)!;
        Assert.Equal(score, rating.Rating);
        Assert.Null(rating.Status);
        var state = CollectionUpdate.From(entry, site, CollectionFields.Status)!;
        Assert.Equal(status, state.Status);
        Assert.Null(state.Rating);
        var both = CollectionUpdate.From(entry, site)!;
        Assert.Equal(rating, both.RetainCurrentFields(entry with { Status = "paused" }));
        Assert.Equal(state, both.RetainCurrentFields(entry with { PersonalRating = 7 }));
        Assert.Null(both.RetainCurrentFields(entry with { Metadata = null }));
        Assert.Null(rating.RetainCurrentFields(entry with { Status = "paused", PersonalRating = 0 }));
    }

    [Fact]
    public async Task VndbValidatesListWriteAndPreservesRemoteCustomLabelsAndOtherFields()
    {
        var store = new TokenStore();
        using var api = new RecordingHandler();
        api.Replies.Enqueue(Json("""{"id":"u21","username":"demo","permissions":["listread"]}"""));
        api.Replies.Enqueue(Json("""{"id":"u21","username":"demo","permissions":["listwrite"]}"""));
        api.Replies.Enqueue(new(HttpStatusCode.NoContent));
        api.Replies.Enqueue(new(HttpStatusCode.NoContent));
        using var http = new HttpClient(api);
        var auth = new VndbAuthorization(store, new VndbAccountProvider(http));
        await auth.SaveAsync(Token, default);
        Assert.Equal(VndbListAccess.Read, auth.ConnectedAccount!.Access);
        var readOnly = await Assert.ThrowsAsync<CollectionSyncException>(() =>
            auth.WriteAsync(new(CollectionSite.Vndb, "v103", 2, 84), auth.ConnectedAccount!, default));
        Assert.Equal(CollectionSyncFailure.MissingPermission, readOnly.Failure);
        Assert.Single(api.Requests);

        await auth.SaveAsync(Token, default);
        var account = Assert.IsType<VndbAccount>(auth.ConnectedAccount);
        Assert.Equal("u21", account.Id);
        await auth.WriteAsync(new(CollectionSite.Vndb, "v103", 2, 84), account, default);
        await auth.WriteAsync(new(CollectionSite.Vndb, "v103", null, 90), account, default);
        Assert.All(api.Requests, r => Assert.Equal("Token " + Token, r.Authorization));
        Assert.Equal("https://api.vndb.org/kana/authinfo", api.Requests[0].Uri);
        Assert.Equal(HttpMethod.Patch, api.Requests[2].Method);
        Assert.Equal("https://api.vndb.org/kana/ulist/v103", api.Requests[2].Uri);
        using var update = JsonDocument.Parse(api.Requests[2].Body!);
        Assert.Equal(new[] { 2 }, Ints(update.RootElement.GetProperty("labels_set")));
        Assert.Equal(new[] { 1, 3, 4, 5 }, Ints(update.RootElement.GetProperty("labels_unset")));
        Assert.Equal(84, update.RootElement.GetProperty("vote").GetInt32());
        Assert.Equal(3, update.RootElement.EnumerateObject().Count());
        Assert.Equal("""{"vote":90}""", api.Requests[3].Body);
    }

    [Fact]
    public async Task ReplacingOrRevokingVndbAccessRejectsAnEarlierConfirmation()
    {
        var store = new TokenStore();
        using var api = new RecordingHandler();
        for (int i = 0; i < 2; i++)
            api.Replies.Enqueue(Json("""{"id":"u21","username":"demo","permissions":["listwrite"]}"""));
        api.Replies.Enqueue(Json("""{"error":"sensitive response"}""", HttpStatusCode.Unauthorized));
        using var http = new HttpClient(api);
        var auth = new VndbAuthorization(store, new VndbAccountProvider(http));
        await auth.SaveAsync(Token, default);
        var earlier = auth.ConnectedAccount!;
        await auth.SaveAsync(OtherToken, default);
        var update = new CollectionUpdate(CollectionSite.Vndb, "v103", 2, null);
        var changed = await Assert.ThrowsAsync<CollectionSyncException>(() =>
            auth.WriteAsync(update, earlier, default));
        Assert.Equal(CollectionSyncFailure.Changed, changed.Failure);
        Assert.Equal(2, api.Requests.Count);
        var rejected = await Assert.ThrowsAsync<CollectionSyncException>(() =>
            auth.WriteAsync(update, auth.ConnectedAccount!, default));
        Assert.Equal(CollectionSyncFailure.Unauthorized, rejected.Failure);
        Assert.DoesNotContain("sensitive response", rejected.Message);
        Assert.Null(auth.ConnectedAccount);
        Assert.NotNull(store.Value);
        await auth.ClearAsync(default);
        Assert.Null(store.Value);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task BangumiWriteUsesOnlyTheExactOwnCollectionAndRequestedFields(HttpStatusCode returnedStatus)
    {
        var access = new BangumiAccessContext();
        var auth = new BangumiAuthorization(new BangumiStore(), new BangumiAccountStub(), access);
        await auth.SaveAsync("synthetic_bangumi_token", default);
        using var api = new RecordingHandler();
        api.Replies.Enqueue(new(returnedStatus));
        using var http = new HttpClient(api);
        var writer = new BangumiCollectionWriter(http, access);
        var captured = access.Capture();
        await writer.WriteAsync(new(CollectionSite.Bangumi, "102", null, 8), captured, default);
        var r = Assert.Single(api.Requests);
        Assert.Equal("https://api.bgm.tv/v0/users/-/collections/102", r.Uri);
        Assert.Equal(HttpMethod.Patch, r.Method);
        Assert.Equal("Bearer synthetic_bangumi_token", r.Authorization);
        Assert.Equal("application/json", r.ContentType);
        Assert.Equal("""{"rate":8}""", r.Body);
        await auth.ClearAsync(default);
        await Assert.ThrowsAsync<CollectionSyncException>(() =>
            writer.WriteAsync(new(CollectionSite.Bangumi, "102", 3, null), captured, default));
        Assert.Single(api.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, CollectionSyncFailure.InvalidResponse)]
    [InlineData(HttpStatusCode.BadGateway, CollectionSyncFailure.InvalidResponse)]
    [InlineData(HttpStatusCode.UnsupportedMediaType, CollectionSyncFailure.UnsupportedMediaType)]
    public async Task BangumiReportsUnexpectedHttpStatusWithoutGuessingOrResending(HttpStatusCode returnedStatus,
        CollectionSyncFailure failure)
    {
        var access = new BangumiAccessContext();
        var auth = new BangumiAuthorization(new BangumiStore(), new BangumiAccountStub(), access);
        await auth.SaveAsync("synthetic_bangumi_token", default);
        using var api = new RecordingHandler();
        api.Replies.Enqueue(Json("""{"detail":"server-only information"}""", returnedStatus));
        using var http = new HttpClient(api);
        var writer = new BangumiCollectionWriter(http, access);

        var error = await Assert.ThrowsAsync<CollectionSyncException>(() => writer.WriteAsync(
            new(CollectionSite.Bangumi, "102", 2, 8), access.Capture(), default));
        Assert.Equal(failure, error.Failure);
        Assert.Contains($"HTTP {(int)returnedStatus}", error.Message);
        Assert.DoesNotContain("server-only", error.Message);
        Assert.Equal(HttpMethod.Post, Assert.Single(api.Requests).Method);
    }

    [Fact]
    public async Task MissingBangumiCollectionDoesNotTurnRatingOnlyIntoAnUpsert()
    {
        var access = new BangumiAccessContext();
        var auth = new BangumiAuthorization(new BangumiStore(), new BangumiAccountStub(), access);
        await auth.SaveAsync("synthetic_bangumi_token", default);
        using var api = new RecordingHandler();
        api.Replies.Enqueue(new(HttpStatusCode.NotFound));
        using var http = new HttpClient(api);
        var writer = new BangumiCollectionWriter(http, access);
        var error = await Assert.ThrowsAsync<CollectionSyncException>(() => writer.WriteAsync(
            new(CollectionSite.Bangumi, "102", null, 8), access.Capture(), default));
        Assert.Equal(CollectionSyncFailure.CollectionUnavailable, error.Failure);
        Assert.Equal(HttpMethod.Patch, Assert.Single(api.Requests).Method);
    }

    [Theory]
    [InlineData(404, """{"code":"UNKNOWN_RECORD_STATE"}""")]
    [InlineData(404, "{}")]
    [InlineData(200, """{"object":"rating","work_id":"101","overall":6}""")]
    [InlineData(200,
        """{"object":"rating","work_id":"101","overall":6,"recommend":"yes","aspect_scores":{"future_dimension":8}}""")]
    public async Task UnreadableOrNewerRemoteReviewCannotBecomeAFreshEightDimensionWrite(int status, string body)
    {
        var access = new NextMoeAuthTests.Fixture();
        await access.SignIn();
        using var api = new RecordingHandler();
        api.Replies.Enqueue(Json(body, (HttpStatusCode)status));
        using var http = new HttpClient(api);
        var update = new CollectionUpdate(CollectionSite.NextMoe, "101", null, 8)
        {
            AspectScores = new(8, 8, 8, 8, 8, 8, 8, 8)
        };
        var result = await new NextMoePersonalApi(http, access.Auth, new())
            .WriteAsync(update, await access.Auth.AuthContext.CaptureAsync(default), default);
        Assert.False(result.RatingSynced);
        Assert.NotNull(result.Error);
        Assert.Equal(HttpMethod.Get, Assert.Single(api.Requests).Method);
    }

    [Fact]
    public async Task NextMoeReportsWhichLinkedWorkCannotBeWritten()
    {
        var access = new NextMoeAuthTests.Fixture();
        await access.SignIn();
        using var api = new RecordingHandler();
        api.Replies.Enqueue(Json("""{"code":"NOT_FOUND"}""", HttpStatusCode.NotFound));
        api.Replies.Enqueue(Json("""{"code":"NOT_FOUND","detail":"sensitive detail"}""", HttpStatusCode.NotFound));
        api.Replies.Enqueue(Json("""{"code":"NOT_FOUND"}""", HttpStatusCode.NotFound));
        using var http = new HttpClient(api);
        var writer = new NextMoePersonalApi(http, access.Auth, new());

        var result = await writer.WriteAsync(new(CollectionSite.NextMoe, "101", 2, null),
            await access.Auth.AuthContext.CaptureAsync(default), default);

        Assert.False(result.StateSynced || result.RatingSynced);
        Assert.Contains("#101", result.Error);
        Assert.DoesNotContain("sensitive detail", result.Error);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Put, HttpMethod.Get },
            api.Requests.Select(request => request.Method));
        Assert.All(api.Requests.Take(2), request => Assert.EndsWith("/me/work-states/101", request.Uri));
        Assert.EndsWith("/catalog/works/101?fields=id,object", api.Requests[2].Uri);
    }

    [Fact]
    public async Task NextMoePlainPersonalNotFoundLooksUpCanonicalCatalogWorkWithoutWritingToIt()
    {
        var access = new NextMoeAuthTests.Fixture();
        await access.SignIn();
        using var api = new RecordingHandler();
        api.Replies.Enqueue(Json("""{"code":"NOT_FOUND"}""", HttpStatusCode.NotFound));
        api.Replies.Enqueue(Json("""{"code":"NOT_FOUND"}""", HttpStatusCode.NotFound));
        api.Replies.Enqueue(Json("""{"code":"ENTITY_MERGED","object":"work","current_id":"4"}""",
            HttpStatusCode.NotFound));
        using var http = new HttpClient(api);
        var writer = new NextMoePersonalApi(http, access.Auth, new());

        var result = await writer.WriteAsync(new(CollectionSite.NextMoe, "212890", 2, 8),
            await access.Auth.AuthContext.CaptureAsync(default), default);

        Assert.False(result.StateSynced || result.RatingSynced);
        Assert.Contains("#212890", result.Error);
        Assert.Contains("#4", result.Error);
        Assert.Equal("4", result.MergedInto);
        var write = Assert.Single(api.Requests, request => request.Method == HttpMethod.Put);
        Assert.EndsWith("/me/work-states/212890", write.Uri);
        Assert.EndsWith("/catalog/works/212890?fields=id,object", api.Requests[2].Uri);
    }

    [Theory]
    [InlineData("work")]
    [InlineData("character")]
    public async Task OnlyAWorkMergeReceiptCanOfferACanonicalCollectionTarget(string objectType)
    {
        var access = new NextMoeAuthTests.Fixture();
        await access.SignIn();
        using var api = new RecordingHandler();
        api.Replies.Enqueue(Json(JsonSerializer.Serialize(new
        {
            code = "ENTITY_MERGED",
            @object = objectType,
            current_id = "333"
        }),
            HttpStatusCode.NotFound));
        using var http = new HttpClient(api);
        var writer = new NextMoePersonalApi(http, access.Auth, new());

        var result = await writer.WriteAsync(new(CollectionSite.NextMoe, "101", 2, 8),
            await access.Auth.AuthContext.CaptureAsync(default), default);

        Assert.False(result.StateSynced || result.RatingSynced);
        Assert.NotNull(result.Error);
        Assert.Equal(objectType == "work", result.Error.Contains("#333", StringComparison.Ordinal));
        var request = Assert.Single(api.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.EndsWith("/me/work-states/101", request.Uri);
    }

    [Fact]
    public async Task NextMoeSyncPreservesCloudReviewAndCompletionWithoutSendingPlaytime()
    {
        var access = new NextMoeAuthTests.Fixture();
        await access.SignIn();
        using var api = new RecordingHandler();
        api.Replies
            .Enqueue(Json("""{"object":"work_state","work_id":"101","state":"doing","completion":"one_route"}"""));
        api.Replies
            .Enqueue(Json("""{"object":"work_state","work_id":"101","state":"done","completion":"one_route"}"""));
        api.Replies
            .Enqueue(
                Json(
                    """{"object":"rating","work_id":"101","overall":7,"recommend":"yes","short_summary":"已写短评","aspect_scores":{"story":9},"spoiler_level":"none","short_summary_html":"<p>...</p>"}"""));
        api.Replies.Enqueue(Json("""{"object":"rating","work_id":"101","overall":8}"""));
        using var http = new HttpClient(api);
        var writer = new NextMoePersonalApi(http, access.Auth, new());
        var result = await writer.WriteAsync(new(CollectionSite.NextMoe, "101", 2, 8),
            await access.Auth.AuthContext.CaptureAsync(default), default);
        Assert.Null(result.Error);
        Assert.True(result.StateSynced && result.RatingSynced);
        Assert.Equal(new[]
        {
            HttpMethod.Get,
            HttpMethod.Put,
            HttpMethod.Get,
            HttpMethod.Put
        }, api.Requests.Select(r => r.Method));
        Assert.All(api.Requests, r => Assert.StartsWith("https://api.nextmoe.dev/v2/me/", r.Uri));
        Assert.Equal("""{"state":"done","completion":"one_route"}""", api.Requests[1].Body);
        using var rating = JsonDocument.Parse(api.Requests[3].Body!);
        Assert.Equal(8, rating.RootElement.GetProperty("overall").GetInt32());
        Assert.Equal("已写短评", rating.RootElement.GetProperty("short_summary").GetString());
        Assert.Equal(9, rating.RootElement.GetProperty("aspect_scores").GetProperty("story").GetInt32());
        Assert.False(rating.RootElement.TryGetProperty("short_summary_html", out _));
        Assert.False(rating.RootElement.TryGetProperty("playtime", out _));
    }

    [Fact]
    public async Task NextMoeEightDimensionalWriteChecksEachAspectEvenWhenTheOverallIsUnchanged()
    {
        var access = new NextMoeAuthTests.Fixture();
        await access.SignIn();
        using var api = new RecordingHandler();
        const string previous =
            """{"object":"rating","work_id":"101","overall":9,"recommend":"yes","short_summary":"已写短评","aspect_scores":{"art":5},"spoiler_level":"portion"}""";
        const string updated =
            """{"object":"rating","work_id":"101","overall":9,"aspect_scores":{"art":8,"story":9,"music":7,"character":8,"route":10,"system":8,"voice":9,"replay_value":9}}""";
        api.Replies.Enqueue(Json(previous));
        api.Replies.Enqueue(Json(updated));
        api.Replies.Enqueue(Json(updated));
        api.Replies.Enqueue(Json(previous));
        api.Replies.Enqueue(Json(previous));
        using var http = new HttpClient(api);
        var writer = new NextMoePersonalApi(http, access.Auth, new());
        var captured = await access.Auth.AuthContext.CaptureAsync(default);
        var update = new CollectionUpdate(CollectionSite.NextMoe, "101", null, 9)
        { AspectScores = new(8, 9, 7, 8, 10, 8, 9, 9) };
        var first = await writer.WriteAsync(update, captured, default);
        Assert.Null(first.Error);
        Assert.True(first.RatingSynced);
        Assert.Equal(HttpMethod.Put, api.Requests[1].Method);
        using var request = JsonDocument.Parse(api.Requests[1].Body!);
        using var response = JsonDocument.Parse(updated);
        foreach (var expected in response.RootElement.GetProperty("aspect_scores").EnumerateObject())
            Assert.Equal(expected.Value.GetInt32(),
                request.RootElement.GetProperty("aspect_scores").GetProperty(expected.Name).GetInt32());
        Assert.Equal("yes", request.RootElement.GetProperty("recommend").GetString());
        Assert.Equal("已写短评", request.RootElement.GetProperty("short_summary").GetString());
        Assert.Equal("portion", request.RootElement.GetProperty("spoiler_level").GetString());
        var repeat = await writer.WriteAsync(update, captured, default);
        Assert.True(repeat.RatingSynced);
        Assert.Equal(3, api.Requests.Count);
        var mismatch = await writer.WriteAsync(update, captured, default);
        Assert.False(mismatch.RatingSynced);
        Assert.NotNull(mismatch.Error);
    }

    [Fact]
    public async Task NextMoeReportsAPartialResultAndKeepsTheConfirmedAccount()
    {
        var access = new NextMoeAuthTests.Fixture();
        await access.SignIn();
        using var api = new RecordingHandler();
        api.Replies.Enqueue(Json("""{"object":"work_state","work_id":"101","state":"done"}"""));
        api.Replies.Enqueue(Json("""{"code":"NOT_FOUND"}""", HttpStatusCode.NotFound));
        api.Replies.Enqueue(Json("""{"code":"VALIDATION_FAILED"}""", HttpStatusCode.UnprocessableEntity));
        using var http = new HttpClient(api);
        var writer = new NextMoePersonalApi(http, access.Auth, new());
        var captured = await access.Auth.AuthContext.CaptureAsync(default);
        var update = new CollectionUpdate(CollectionSite.NextMoe, "101", 2, 8);
        var partial = await writer.WriteAsync(update, captured, default);
        Assert.True(partial.StateSynced);
        Assert.False(partial.RatingSynced);
        Assert.NotNull(partial.Error);
        await access.Auth.SignOutAsync(default);
        var stale = await writer.WriteAsync(update, captured, default);
        Assert.False(stale.StateSynced || stale.RatingSynced);
        Assert.NotNull(stale.Error);
        Assert.Equal(3, api.Requests.Count);
    }

    [Fact]
    public async Task BatchRechecksOwnershipFieldsAndAccessBetweenWrites()
    {
        var f = new PersonalSyncTests.Fixture();
        await f.Login();
        await using var next = new NextMoeSettingsViewModel(f.Identity.Auth, f.Sync);
        var context = new BangumiAccessContext();
        using var bangumi = new BangumiSettingsViewModel(new(new BangumiStore(), new BangumiAccountStub(), context));
        using var http = new HttpClient(new RecordingHandler());
        var vndb = new VndbSettingsViewModel(new(new TokenStore(), new VndbAccountProvider(http)));
        var first = Entry() with { PersonalRating = 8 };
        var second = first with { Id = "entry2", Metadata = first.Metadata! with { Id = "202" } };
        LibrarySnapshot current = new([first, second], LibraryRecovery.Main);
        var writer = new CallbackWriter(() =>
        {
            current = current with { Entries = [first, second with { PersonalRating = 4 }] };
            return new(true, false, "评分失败");
        });
        CollectionTargets Capture() => new(vndb, bangumi, next, new BangumiCollectionWriter(http, context),
            writer, () => current);
        var targets = Capture();
        var batch = targets.Prepare(CollectionSite.NextMoe, [new(first, CollectionFields.All),
            new(second, CollectionFields.Rating)]);
        var result = await targets.SubmitAsync(batch, _ => { }, default);
        Assert.True(result.Failed);
        Assert.True(result.NeedsReview);
        Assert.Equal(0, batch.Completed);
        Assert.Equal(2, result.Problems.Count);
        Assert.Contains("游玩状态已写入", result.Problems[0].Reason);
        Assert.Contains("变更", result.Problems[1].Reason);
        Assert.Equal(1, writer.Writes);

        current = current with { Entries = [first, first with { Id = "alias" }] };
        var ambiguous = targets.Prepare(CollectionSite.NextMoe, [new(first, CollectionFields.All)]);
        var duplicate = await targets.SubmitAsync(ambiguous, _ => { }, default);
        Assert.Contains("多部", Assert.Single(duplicate.Problems).Reason);
        current = current with { Entries = [first, second] };
        var queued = targets.Prepare(CollectionSite.NextMoe, [new(first, CollectionFields.All),
            new(second, CollectionFields.All)]);
        f.Identity.Protocol.Account = "99";
        await f.Identity.Auth.SignInAsync(default);
        var revoked = await targets.SubmitAsync(queued, _ => { }, default);
        Assert.True(revoked.Failed);
        Assert.Equal(2, revoked.Problems.Count);
        Assert.All(revoked.Problems, p => Assert.Contains("尚未提交", p.Reason));
        Assert.Equal(1, writer.Writes);
    }

    private sealed class CallbackWriter(Func<NextMoeCollectionResult> reply) : INextMoeCollectionWriter
    {
        public int Writes { get; private set; }

        public Task<NextMoeCollectionResult> WriteAsync(CollectionUpdate update, OnlineAuthSnapshot expected,
            CancellationToken cancellation)
        {
            Writes++;
            return Task.FromResult(reply());
        }
    }

    private static LibraryEntry Entry()
    {
        var metadata = new WorkMetadata("101", "合成作品", "合成作品", [], null, null, null,
            null, "", null, null, [], [], [], [], [new("vndb", "v103", "https://vndb.org/v103"),
            new("bangumi", "102", "https://bgm.tv/subject/102")],
            null, null, "");
        return new("entry", "合成作品", false, metadata, [], null, "playing", null, false, [], [], "",
            0, 0, [], "", null, null, null, new(false, null));
    }

    private static int[] Ints(JsonElement value) => value.EnumerateArray().Select(i => i.GetInt32()).ToArray();

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) => new(code)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public readonly Queue<HttpResponseMessage> Replies = new();
        public readonly List<(HttpMethod Method, string Uri, string? Authorization, string? Body,
            string? ContentType)> Requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellation),
                request.Content?.Headers.ContentType?.ToString()));
            return Replies.Dequeue();
        }
    }

    private sealed class TokenStore : IVndbCredentialStore
    {
        public VndbCredential? Value;

        public Task<VndbCredential?> ReadAsync(CancellationToken cancellation) => Task.FromResult(Value);

        public Task SaveAsync(VndbCredential? credential, CancellationToken cancellation)
        {
            Value = credential;
            return Task.CompletedTask;
        }
    }

    private sealed class BangumiStore : IBangumiCredentialStore
    {
        public Task<string?> ReadAsync(CancellationToken cancellation) => Task.FromResult<string?>(null);

        public Task SaveAsync(string token, CancellationToken cancellation) => Task.CompletedTask;
        public Task ClearAsync(CancellationToken cancellation) => Task.CompletedTask;
    }

    private sealed class BangumiAccountStub : IBangumiAccountProvider
    {
        public Task<BangumiAccount> ValidateAsync(string token, CancellationToken cancellation) =>
            Task.FromResult(new BangumiAccount("21", "demo", "Demo"));
    }
}
