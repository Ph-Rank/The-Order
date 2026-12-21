using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using Xunit;
using Xunit.Abstractions;

namespace TheOrder.Tests;

[Collection("Transaction remediation")]
public sealed class OfflineClientPerformanceTests(ITestOutputHelper output)
{
    private const string Clock = "2026-10-04T00:00:00.000Z";
    private static readonly LegacyLibraryCodec Codec = new();

    private static byte[] Library(int count) => Codec.Encode([.. Enumerable.Range(0, count).Select(i =>
        new LibraryEntry($"g-{i:D5}", $"合成作品 {i:D5}", false, null, [], null, i % 2 == 0 ? "playing" : "planned", i % 11,
            i % 3 == 0, [$"分类 {i % 9}"], [$"标签 {i % 13}"], "合成笔记", i * 60, 0, [], Clock, null, null,
            null, new(false, null)))], Clock);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingTheFirstRowKeepsUnchangedSearchRowsAndRecountsFacets(bool native)
    {
        using var profile = new TransactionProfile(Library(9));
        ILibraryCodec codec = native ? new NativeLibraryCodec() : Codec;
        await using var client = new OfflineLibraryClient(ct =>
            NativeProfileStore.OpenLibraryAsync(codec, new(profile.Root), ct), new LegacyClientTextRules());
        await client.LoadAsync(default);
        var before = await client.QueryAsync(new(), default);
        var selected = before.Items.Single(row => row.Id == "g-00005");
        Assert.True((await client.RemoveEntriesAsync(["g-00000"], default)).IsCommitted);
        Assert.True((await client.BatchAsync(["g-00001"], new() { Favorite = true }, default)).IsCommitted);
        var after = await client.QueryAsync(new(), default);
        Assert.Equal(8, after.Total);
        Assert.DoesNotContain("分类 0", after.Categories);
        Assert.DoesNotContain("标签 0", after.Tags);
        Assert.Equal(4, after.StatusCounts["playing"]);
        Assert.True(after.Items.Single(row => row.Id == "g-00001").Favorite);
        var match = Assert.Single((await client.QueryAsync(new("00005"), default)).Items);
        Assert.Equal(selected, match);
        // The legacy test codec reparses all rows. The shipped native codec preserves them.
        if (native) Assert.Same(selected, match);
    }

    [Fact]
    public async Task FullOrderWithLinguisticallyEqualIdsDoesNotChangeFilteredTieOrder()
    {
        // All IDs are different on disk yet tied by the production en-US comparer.
        var entries = Codec.Decode(Library(48)).Select((entry, i) => entry with
        {
            Id = "tie" + new string('\u00AD', i + 1),
            Name = "相同标题",
            Favorite = i % 2 == 0
        }).ToImmutableArray();
        var text = new LegacyClientTextRules();
        Assert.All(entries, e => Assert.Equal(0, text.CompareIds(entries[0].Id, e.Id)));
        using var profile = new TransactionProfile(Codec.Encode(entries, Clock));
        await using var client = new OfflineLibraryClient(ct =>
            NativeProfileStore.OpenLibraryAsync(Codec, new(profile.Root), ct), text);
        Assert.Equal(ClientOutcome.Success, (await client.LoadAsync(default)).Outcome);
        var filter = new LibraryQuery(Sort: "name", Favorites: true);
        var filteredFirst = (await client.QueryAsync(filter, default)).Items.Select(i => i.Id).ToArray();
        var full = (await client.QueryAsync(filter with { Favorites = false }, default)).Items;
        // This fixture distinguishes the unstable result of these two actual sorts.
        Assert.False(filteredFirst.SequenceEqual(full.Where(i => i.Favorite).Select(i => i.Id)));
        Assert.Equal(filteredFirst, (await client.QueryAsync(filter, default)).Items.Select(i => i.Id));
        Assert.True((await client.BatchAsync([entries[0].Id], new BulkPersonalPatch
        { Favorite = new(true, false) }, default)).IsCommitted);
        Assert.DoesNotContain((await client.QueryAsync(filter, default)).Items, i => i.Id == entries[0].Id);
    }

    [Fact]
    public async Task SubstringTermsCannotCrossFieldBoundariesEvenWithCustomTextRules()
    {
        var original = Codec.Decode(Library(1))[0];
        ImmutableArray<LibraryEntry> games =
        [
            original with { Id = "separate", Name = "left", Categories = ["right"] },
            original with { Id = "one", Name = "left!right", Categories = [] }
        ];
        using var profile = new TransactionProfile(Codec.Encode(games, Clock));
        await using var client = new OfflineLibraryClient(ct =>
            NativeProfileStore.OpenLibraryAsync(Codec, new(profile.Root), ct), new LiteralTextRules());
        Assert.Equal(ClientOutcome.Success, (await client.LoadAsync(default)).Outcome);
        Assert.Empty((await client.QueryAsync(new("leftright"), default)).Items);
        Assert.Empty((await client.QueryAsync(new("left\0\0\0right"), default)).Items);
        Assert.Equal("one", Assert.Single((await client.QueryAsync(new("left\0right"), default)).Items).Id);
        Assert.Equal(2, (await client.QueryAsync(new("right"), default)).Items.Length);
    }

    private sealed class LiteralTextRules : IClientTextRules
    {
        public string NormalizeSearch(string value) => value.Replace('!', '\0');
        public ImmutableArray<string> QueryTerms(string value) => [value];
        public int CompareNames(string a, string b) => string.CompareOrdinal(a, b);
        public int CompareIds(string a, string b) => string.CompareOrdinal(a, b);
    }

    [Fact]
    public async Task RepeatedQueriesPreserveOrderingAcrossInterleavedFiltersAndSorts()
    {
        bool measure = Environment.GetEnvironmentVariable("THE_ORDER_QUERY_REPLAY") == "1";
        int size = measure ? 10000 : 72;
        var codec = new NativeLibraryCodec();
        using var profile = new TransactionProfile(codec.Encode(Performance.Program.Dataset(size), Clock));
        await using var client = new OfflineLibraryClient(ct =>
            NativeProfileStore.OpenLibraryAsync(codec, new(profile.Root), ct), new LegacyClientTextRules());
        Assert.Equal(ClientOutcome.Success, (await client.LoadAsync(default)).Outcome);
        long beforeIndex = measure ? GC.GetTotalMemory(true) : 0;
        long beforeAllocation = measure ? GC.GetTotalAllocatedBytes(true) : 0;
        var watch = Stopwatch.StartNew();
        Assert.Equal(size, (await client.QueryAsync(new(), default)).Items.Length);
        var firstMs = watch.Elapsed.TotalMilliseconds;
        long indexAllocation = measure ? GC.GetTotalAllocatedBytes(true) - beforeAllocation : 0;
        long indexRetained = measure ? GC.GetTotalMemory(true) - beforeIndex : 0;
        var queries = Performance.Program.Queries()
            .Where(q => q.Name is "exact-title" or "prefix" or "alias" or "no-match" or "common" or
                "sort-added" or "sort-rating" or "favorite").ToArray();
        var expected = new Dictionary<string, string[]>();
        var samples = queries.ToDictionary(q => q.Name, _ => new List<double>());
        int warmups = measure ? 25 : 1;
        for (int round = 0; round < warmups + (measure ? 41 : 2); round++)
        {
            for (int i = 0; i < queries.Length; i++)
            {
                var (name, query) = queries[(i + round) % queries.Length];
                watch.Restart();
                var result = await client.QueryAsync(query, default);
                var duration = watch.Elapsed.TotalMilliseconds;
                if (round == 0)
                    expected[name] = result.Items.Select(x => x.Id).ToArray();
                else if (round == warmups) Assert.Equal(expected[name], result.Items.Select(x => x.Id));
                if (round >= warmups) samples[name].Add(duration);
            }
        }
        if (measure)
        {
            long beforeRemainingOrders = GC.GetTotalMemory(true);
            foreach (var sort in new[] { "name", "recent", "playtime" })
                Assert.Equal(size, (await client.QueryAsync(new(Sort: sort), default)).Items.Length);
            long remainingOrdersRetained = GC.GetTotalMemory(true) - beforeRemainingOrders;
            var digests = expected.ToDictionary(x => x.Key,
                x => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(string.Join("\n", x.Value)))));
            output.WriteLine(JsonSerializer.Serialize(new
            {
                size,
                firstMs,
                indexAllocation,
                indexRetained,
                remainingOrdersRetained,
                digests,
                milliseconds = samples
            }));
        }
    }

    // These are Application timings, not XAML first-paint, scrolling or visual virtualization evidence.
    [Theory, Trait("Category", "Performance")]
    [InlineData(1000)]
    [InlineData(5000)]
    [InlineData(10000)]
    public async Task LargeOfflineProjectionQueryAndSingleDetail(int count)
    {
        using var p = new TransactionProfile(Library(count));
        await using var client = new OfflineLibraryClient(ct =>
            NativeProfileStore.OpenLibraryAsync(Codec, new(p.Root), ct), new LegacyClientTextRules());
        var clock = Stopwatch.StartNew();
        Assert.Equal(ClientOutcome.Success, (await client.LoadAsync(default)).Outcome);
        var load = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        Assert.Equal(count, (await client.QueryAsync(new(), default)).Items.Length);
        var index = clock.Elapsed.TotalMilliseconds;
        foreach (var (name, query) in new[]
        {
            ("search", new LibraryQuery("合成 000")),
            ("sort", new LibraryQuery(Sort: "rating")),
            ("filter", new LibraryQuery(Status: "playing", Favorites: true))
        })
        {
            var runs = new List<double>();
            for (var round = 0; round < 4; round++)
            {
                clock.Restart();
                var result = await client.QueryAsync(query, default);
                var elapsed = clock.Elapsed.TotalMilliseconds;
                Assert.NotEmpty(result.Items);
                if (round > 0) runs.Add(elapsed);
                if (name == "filter")
                    Assert.All(result.Items, item =>
                    {
                        Assert.True(item.Favorite);
                        Assert.Equal("playing", item.Status);
                    });
                if (name == "sort") Assert.Equal(10, result.Items[0].Rating);
            }
            runs.Sort();
            output
                .WriteLine(
                    $"APPLICATION count={count} operation={name} warmup=1 measured=3 medianMs={runs[1]:F2} minMs={runs[0]:F2} maxMs={runs[2]:F2}");
        }
        var details = await client.DetailsAsync($"g-{count - 1:D5}", default);
        Assert.Equal($"合成作品 {count - 1:D5}", details.Entry.Name);
        output.WriteLine($"APPLICATION count={count} loadMs={load:F1} firstIndexMs={index:F1}; not UI evidence");
    }

    [Fact]
    public async Task ProjectionWorkRunsOffUiAndPublishedStateReturnsToUi()
    {
        using var p = new TransactionProfile(Library(1000));
        await SingleThread.Run(async () =>
        {
            var ui = Environment.CurrentManagedThreadId;
            var text = new CheckedText(ui);
            await using var client = new OfflineLibraryClient(ct =>
                NativeProfileStore.OpenLibraryAsync(Codec, new(p.Root), ct), text);
            await using var vm = new WorkspaceViewModel(client, new IsolatedUiPreferencesStore(new(p.Root)));
            var notifications = 0;
            vm.PropertyChanged += (_, _) =>
            {
                Assert.Equal(ui, Environment.CurrentManagedThreadId);
                notifications++;
            };
            await vm.InitializeAsync();
            await vm.SetQueryAsync(new("合成", Sort: "name"));
            await vm.NavigateAsync(WorkspacePage.Details, "g-00000", () => Task.FromResult(UnsavedChoice.Stay));
            vm.Draft!.Notes = "changed";
            vm.Draft.Rating = "3^5";
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new InputCulture(ui);
                Assert.True((await vm.SaveAsync()).IsCommitted);
                Assert.Equal(3.5, (await client.DetailsAsync("g-00000", default)).Entry.PersonalRating);
                Assert.True((await vm.ApplyBatchAsync(["g-00000"], default, default, "one，one",
                    "two,Three", false, "4^5")).IsCommitted);
                var entry = (await client.DetailsAsync("g-00000", default)).Entry;
                Assert.Equal(4.5, entry.PersonalRating);
                Assert.Equal<string>(["分类 0", "one"], entry.Categories);
                Assert.Equal<string>(["标签 0", "two", "Three"], entry.CustomTags);
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
            Assert.True(text.Calls > 1000);
            Assert.True(notifications > 0);
        }).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task LargeValidReadOnlyFlowsThroughProductionClientAndPresentation()
    {
        var small = Codec.Decode(Library(2));
        var entries = small.Select(e => e with
        {
            Sessions = [.. Enumerable.Range(0, 100000).Select(i => new PlaySession("s-" + i, Clock, Clock, 1))],
            TotalPlaySeconds = 100000
        }).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "kun-gal-manager",
            version = 1,
            exportedAt = Clock,
            games = entries.Select(LegacyLibraryCodec.Project)
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var p = new TransactionProfile(bytes);
        await using var client = new OfflineLibraryClient(ct =>
            NativeProfileStore.OpenLibraryAsync(Codec, new(p.Root), ct), new LegacyClientTextRules());
        await using var vm = new WorkspaceViewModel(client, new IsolatedUiPreferencesStore(new(p.Root)));
        await vm.InitializeAsync();
        Assert.True(vm.IsLoaded);
        Assert.True(vm.IsReadOnly);
        Assert.False(vm.CanEdit);
        Assert.Equal(2, vm.Items.Count);
        await vm.NavigateAsync(WorkspacePage.Details, "g-00000", () => Task.FromResult(UnsavedChoice.Stay));
        vm.Draft!.Notes = "rejected";
        Assert.False(vm.CanSave);
        Assert.Equal(ClientOutcome.ReadOnly, (await vm.SaveAsync()).Outcome);
        Assert.Equal(ClientOutcome.ReadOnly, (await client.BatchAsync(["g-00000"], new()
        {
            Favorite = new(true, true)
        }, default)).Outcome);
        Assert.Equal(bytes, File.ReadAllBytes(p.Main));
        Assert.False(File.Exists(p.Backup));
    }

    // Only background parsing may accept the sentinel decimal separator in either editor.
    private sealed class InputCulture(int ui) : CultureInfo("en-US")
    {
        public override object? GetFormat(Type? formatType) =>
            formatType == typeof(NumberFormatInfo) && Environment.CurrentManagedThreadId != ui &&
                SynchronizationContext.Current is null
                ? new NumberFormatInfo { NumberDecimalSeparator = "^" } : base.GetFormat(formatType);
    }

    private sealed class CheckedText(int ui) : IClientTextRules
    {
        private readonly LegacyClientTextRules inner = new();
        public int Calls;

        private void Check()
        {
            Assert.NotEqual(ui, Environment.CurrentManagedThreadId);
            Assert.Null(SynchronizationContext.Current);
            Calls++;
        }

        public string NormalizeSearch(string value)
        {
            Check();
            return inner.NormalizeSearch(value);
        }

        public ImmutableArray<string> QueryTerms(string value)
        {
            Check();
            return inner.QueryTerms(value);
        }

        public int CompareNames(string a, string b)
        {
            Check();
            return inner.CompareNames(a, b);
        }

        public int CompareIds(string a, string b)
        {
            Check();
            return inner.CompareIds(a, b);
        }
    }

    private sealed class SingleThread : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = new();

        public override void Post(SendOrPostCallback callback, object? state) => queue.Add((callback, state));

        public static Task Run(Func<Task> action)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            new Thread(() =>
            {
                var context = new SingleThread();
                SetSynchronizationContext(context);
                context.Post(async _ =>
                {
                    try
                    {
                        await action();
                        done.SetResult();
                    }
                    catch (Exception e)
                    {
                        done.SetException(e);
                    }
                    finally
                    {
                        context.queue.CompleteAdding();
                    }
                }, null);
                foreach (var (callback, state) in context.queue.GetConsumingEnumerable()) callback(state);
                context.queue.Dispose();
            })
            { IsBackground = true, Name = "Offline presentation test UI" }.Start();
            return done.Task;
        }
    }
}
