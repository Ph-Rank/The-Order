using System.Text.Json;
using TheOrder.Application;
using TheOrder.Infrastructure.Online;
using Xunit;

namespace TheOrder.Tests;

public sealed class BookBibliographyServiceTests
{
    private static readonly DateTimeOffset Stamp = new(2026, 10, 15, 0, 0, 0, TimeSpan.Zero);

    public static BookPublication Publication(string id = "000008005812") =>
        new(id, "Clannad : 光見守る坂道で", "Clannad", null,
        ["9784840232500"], [], ["Key 文&原作", "ごとP イラスト"], ["メディアワークス"], [], "2005.11", null, ["jpn"], false, Stamp);

    private static BookSource Source() => new(new("Bangumi", "48", BookEntityLevel.Publication),
        "CLANNAD", "CLANNAD", "小说", ["Key"], ["9784840232500"], null);

    private sealed class Store : IMediaMetadataCache<BookCacheValue>, IBookPublicationBindings
    {
        public Dictionary<string, BookCacheValue> Cached = new();
        public Dictionary<string, BookPublicationBinding[]> Choices = new();
        public bool Refuse;

        public Task<BookCacheValue?> ReadAsync(string key, CancellationToken c)
        {
            c.ThrowIfCancellationRequested();
            return Task.FromResult(Cached.GetValueOrDefault(key));
        }

        public Action? AfterCacheWrite;

        public Task WriteAsync(BookCacheValue v, CancellationToken c)
        {
            c.ThrowIfCancellationRequested();
            Cached[v.Key] = v;
            AfterCacheWrite?.Invoke();
            return Task.CompletedTask;
        }

        public Task<BookPublicationBinding[]> ReadAsync(BookIdentity key, CancellationToken c)
        {
            c.ThrowIfCancellationRequested();
            return Task.FromResult(Choices.GetValueOrDefault(key.Key) ?? []);
        }

        public Task UpdateAsync(BookIdentity key, Func<BookPublicationBinding[], BookPublicationBinding[]?> update,
            CancellationToken c)
        {
            c.ThrowIfCancellationRequested();
            if (Refuse) throw new IOException();
            lock (Choices)
                if (update(Choices.GetValueOrDefault(key.Key) ?? []) is { } values)
                    Choices[key.Key] = values;
            return Task.CompletedTask;
        }
    }

    private sealed class Provider : IBookBibliographyProvider
    {
        public int Fetches, Searches;
        public MetadataFailure? Failure;
        public Func<CancellationToken, Task<BookPublication>>? Fetch;

        public Task<BookPublication> FetchAsync(string id, CancellationToken c)
        {
            Fetches++;
            if (Failure is { } f) throw new BookProviderException(f, "fixture");
            return Fetch?.Invoke(c) ?? Task.FromResult(Publication(id));
        }

        public Task<BookSearchPage> SearchAsync(BookSearchQuery q, CancellationToken c)
        {
            Searches++;
            return Task.FromResult(new BookSearchPage([Publication()], 1, null, Stamp));
        }
    }

    [Theory]
    [InlineData("4-8402-3250-4", "9784840232500")]
    [InlineData("4044292019", "9784044292010")]
    [InlineData("9784840232501", null)]
    [InlineData("http://example.org/ISBN", null)]
    public void IsbnUsesCheckDigitsAndDoesNotCreateWorkIdentity(string input, string? expected) =>
        Assert.Equal(expected, BookIsbn.Normalize(input));

    [Fact]
    public void NdlIdsKeepNineOrTwelveDigitsAndNeverPadThem()
    {
        Assert.True(BookValidation.NdlId("025691306"));
        Assert.True(BookValidation.NdlId("000008005812"));
        Assert.False(BookValidation.NdlId("8152373"));
        Assert.NotEqual(new BookIdentity("NDL", "025691306", BookEntityLevel.Publication).Key,
            new BookIdentity("NDL", "000025691306", BookEntityLevel.Publication).Key);
    }

    [Fact]
    public async Task CachedIsbnSearchMustStillMatchTheRequestedEdition()
    {
        var store = new Store();
        var provider = new Provider();
        var service = new BookBibliographyService(provider, store, clock: () => Stamp);
        var query = new BookSearchQuery("", "9784840232500");
        store.Cached[query.Key] = new(query.Key, Stamp,
            Search: new([Publication() with { Isbns = ["9784044292010"] }], 1, null, Stamp));
        Assert.True(BookValidation.Cache(store.Cached[query.Key]));
        var current = await service.SearchAsync(query, false, default);
        Assert.Contains(query.Isbn, Assert.Single(current.Page.Publications).Isbns);
        Assert.Equal(1, provider.Searches);
    }

    [Fact]
    public async Task SearchingNeverCreatesBindingAndConfirmedChoiceSurvivesServiceRestart()
    {
        var store = new Store();
        var provider = new Provider();
        var source = Source();
        var service = new BookBibliographyService(provider, store, store, () => Stamp);
        await service.SearchAsync(new("CLANNAD"), false, default);
        Assert.Empty(await service.BindingsAsync(source, default));
        await service.ConfirmAsync(source, Publication(), default);
        Assert.Equal(1, provider.Fetches);
        Assert.Single(await new BookBibliographyService(provider, store, store).BindingsAsync(source, default));
        Assert.True(Assert.Single(await service.BindingsAsync(source with
        {
            OriginalTitle = "different volume"
        }, default)).NeedsReview);
        await service.RemoveAsync(source, Publication().Id, default);
        Assert.Empty(await service.BindingsAsync(source, default));
    }

    [Fact]
    public async Task IsbnConflictAndAggregateCannotBeConfirmedAndSameTitleDoesNotOverrideThem()
    {
        var service = new BookBibliographyService(new Provider(), choices: new Store());
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ConfirmAsync(Source() with
        {
            Isbns = ["9784044292010"]
        }, Publication(), default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConfirmAsync(Source(), Publication() with { IsAggregate = true }, default));
    }

    [Theory]
    [InlineData(MetadataFailure.Timeout)]
    [InlineData(MetadataFailure.Unavailable)]
    public async Task SearchFactsCannotReplaceAnIndependentRecordWhenSaving(MetadataFailure failure)
    {
        var store = new Store();
        var provider = new Provider();
        var service = new BookBibliographyService(provider, store, store, () => Stamp);
        var search = await service.SearchAsync(new("CLANNAD"), false, default);
        provider.Failure = failure;
        await Assert.ThrowsAsync<BookProviderException>(() =>
            service.ConfirmAsync(Source(), search.Page.Publications[0], default));
        Assert.Equal(1, provider.Fetches);
        Assert.Empty(await service.BindingsAsync(Source(), default));
        Assert.True((await service.SearchAsync(new("CLANNAD"), false, default)).FromCache);
    }

    [Fact]
    public async Task ChangedIndependentRecordCannotSilentlyReplaceTheCandidate()
    {
        var store = new Store();
        var provider = new Provider { Fetch = _ => Task.FromResult(Publication() with { Title = "另一版次" }) };
        var service = new BookBibliographyService(provider, store, store, () => Stamp);
        var search = await service.SearchAsync(new("CLANNAD"), false, default);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConfirmAsync(Source(), search.Page.Publications[0], default));
        Assert.Empty(await service.BindingsAsync(Source(), default));
        Assert.Equal(1, provider.Fetches);
    }

    [Fact]
    public async Task UnknownEditionAndSameIsbnRecordsDoNotMergeByIsbn()
    {
        var provider = new Provider();
        var store = new Store();
        var source = Source() with { Identity = new("Bangumi", "149014", BookEntityLevel.Series), Isbns = [] };
        var service = new BookBibliographyService(provider, store, store, () => Stamp);
        await service.ConfirmAsync(source, Publication(), default);
        await service.ConfirmAsync(source, Publication("000008005813"), default);
        Assert.Equal(2, (await service.BindingsAsync(source, default)).Length);
    }

    [Fact]
    public async Task PersistenceFailureCannotClaimConfirmedChoice()
    {
        var store = new Store { Refuse = true };
        var service = new BookBibliographyService(new Provider(), store, store, () => Stamp);
        await Assert.ThrowsAsync<IOException>(() => service.ConfirmAsync(Source(), Publication(), default));
        Assert.Empty(await service.BindingsAsync(Source(), default));
    }

    [Fact]
    public async Task CacheAndStaleOfflineFallbackButInvalidOrUnavailableDoesNotReviveOldData()
    {
        var now = Stamp;
        var provider = new Provider();
        var store = new Store();
        var service = new BookBibliographyService(provider, store, store, () => now);
        Assert.False((await service.LoadAsync(Publication().Id, false, default)).FromCache);
        Assert.True((await service.LoadAsync(Publication().Id, false, default)).FromCache);
        now += TimeSpan.FromDays(8);
        provider.Failure = MetadataFailure.Offline;
        Assert.True((await service.LoadAsync(Publication().Id, false, default)).IsStale);
        provider.Failure = MetadataFailure.InvalidResponse;
        await Assert.ThrowsAsync<BookProviderException>(() => service.LoadAsync(Publication().Id, true, default));
        provider.Failure = MetadataFailure.Unavailable;
        await Assert.ThrowsAsync<BookProviderException>(() => service.LoadAsync(Publication().Id, true, default));
        now += TimeSpan.FromDays(40);
        provider.Failure = MetadataFailure.Offline;
        await Assert.ThrowsAsync<BookProviderException>(() => service.LoadAsync(Publication().Id, false, default));
    }

    [Fact]
    public async Task CancellationDoesNotPublishLateCacheOrChoice()
    {
        var done = new TaskCompletionSource<BookPublication>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new Provider { Fetch = _ => done.Task };
        var store = new Store();
        var c = new CancellationTokenSource();
        var pending = new BookBibliographyService(provider, store, store).LoadAsync(Publication().Id, false, c.Token);
        c.Cancel();
        done.SetResult(Publication());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(store.Cached);
        Assert.Empty(store.Choices);
    }

    [Fact]
    public async Task CancellationAfterAtomicCacheReplacementRetainsAcknowledgedPublication()
    {
        var store = new Store();
        var provider = new Provider();
        var service = new BookBibliographyService(provider, store, clock: () => Stamp);
        var id = Publication().Id;
        var previous = await service.LoadAsync(id, false, default);
        using var cancellation = new CancellationTokenSource();
        store.AfterCacheWrite = cancellation.Cancel;
        provider.Fetch = _ => Task.FromResult(previous.Publication with { Title = "Revised" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.LoadAsync(id, true, cancellation.Token));
        var current = await service.LoadAsync(id, false, default);
        Assert.True(current.FromCache);
        Assert.Equal("Revised", current.Publication.Title);
        Assert.Equal(current.Publication, store.Cached["publication:" + id].Publication);
        Assert.Equal(2, provider.Fetches);
    }

    [Fact]
    public async Task RejectedFreshRecordDoesNotReturnFromDiskAfterRestart()
    {
        var store = new Store();
        var provider = new Provider();
        var service = new BookBibliographyService(provider, store, store, () => Stamp);
        await service.LoadAsync(Publication().Id, false, default);
        provider.Failure = MetadataFailure.Unavailable;
        await Assert.ThrowsAsync<BookProviderException>(() => service.LoadAsync(Publication().Id, true, default));
        provider.Failure = MetadataFailure.Offline;
        await Assert.ThrowsAsync<BookProviderException>(() => new BookBibliographyService(provider,
            store, store, () => Stamp).LoadAsync(Publication().Id, false, default));
    }

    [Fact]
    public void BookInfoboxKeepsSeriesAndPublicationFactsWithoutInventingAuthorRoles()
    {
        using var json = JsonDocument
            .Parse(
                """{"series":false,"volumes":0,"eps":0,"infobox":[{"key":"ISBN","value":"9784840232500"},{"key":"插图","value":"ごとP"},{"key":"作者","value":[{"v":"Key"}]},{"key":"册数","value":[{"k":"Web版","v":"24卷"},{"k":"书籍版","v":"26卷"}]}]}""");
        var f = BangumiBookFactsMapping.Map(json.RootElement);
        Assert.Equal(BookEntityLevel.Publication, f.Level);
        Assert.Equal("ごとP", Assert.Single(f.Illustrators));
        Assert.Equal("Web版 · 24卷", f.RawFacts.Single(x => x.Name == "册数").Values[0]);
        Assert.True(f.IsValid);
        Assert.Equal(BookEntityLevel.Series, (f with { IsSeries = true }).Level);
    }

    [Fact]
    public void AnimePremiereHeuristicDoesNotBindBooksAndSingleVolumeCannotBindMultiVolume()
    {
        var source = new AniListSource("149015", AniListMediaKind.Manga, "CLANNAD", "CLANNAD",
            "2005-11-07", "漫画", null, [])
        {
            BookLevel = BookEntityLevel.Publication
        };
        var m = new AniListMedia(32598, null, AniListMediaKind.Manga, "CLANNAD", "CLANNAD", "",
            "MANGA", "FINISHED", null, "2005-11-07", null, null, 30, 8, []);
        Assert.False(AniListMatching.Assess(source, m).StrongEvidence);
        Assert.True(AniListMatching.Assess(source, m).Conflict);
    }

    [Fact]
    public void CachedBooksRequireCompleteFactsAndAnExactRecordIdentity()
    {
        var publication = Publication();
        var cache = new BookCacheValue("publication:" + publication.Id, Stamp, Publication: publication);
        Assert.True(BookValidation.Cache(cache));
        Assert.False(BookValidation.Cache(cache with { Key = "publication:123456789" }));
        Assert.False(BookValidation.Cache(cache with { Publication = publication with { Languages = default } }));
        Assert.False(BookValidation.Page(new(default, 0, null, Stamp)));
        Assert.False((Source() with { Creators = default }).IsValid);
    }

    [Fact]
    public void NullIsbnIsNeverIdentityEvidenceOrValidCachedMetadata()
    {
        Assert.False(BookValidation.Isbns([null!]));
        Assert.False(BookValidation.Publication(Publication() with { Isbns = [null!] }));
        Assert.False((Source() with { Isbns = [null!] }).IsValid);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    public void MalformedBookInfoboxIsControlledFailure(string bad)
    {
        using var json = JsonDocument.Parse("{\"infobox\":[" + bad + "]}");
        var e = Assert.Throws<BangumiRelationsException>(() => BangumiBookFactsMapping.Map(json.RootElement));
        Assert.Equal(MetadataFailure.InvalidResponse, e.Failure);
    }
}
