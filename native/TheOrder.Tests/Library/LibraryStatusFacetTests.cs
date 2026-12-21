using System.Text;
using System.Text.Json;
using TheOrder.Application;
using TheOrder.Infrastructure.Legacy;
using Xunit;

namespace TheOrder.Tests;

// The shelf's play-status switcher shows, for each status, what choosing it would contain under every
// other active condition. The counts therefore must not depend on the status condition itself.
public sealed class LibraryStatusFacetTests
{
    [Fact]
    public async Task StatusCountsIgnoreOnlyTheStatusConditionAndMatchEachChoice()
    {
        using var oracle = JsonDocument
            .Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "offline-ui-oracle.json")));
        var input = Encoding.UTF8.GetBytes("{\"format\":\"kun-gal-manager\",\"version\":1,\"games\":" +
            oracle.RootElement.GetProperty("games").GetRawText() + "}");
        using var profile = new TransactionProfile(input);
        await using var client = new OfflineLibraryClient(ct => Task.Run(() => profile.Open(null), ct),
            new LegacyClientTextRules());
        await client.LoadAsync(default);

        foreach (var favorites in new[] { false, true })
        {
            var all = await client.QueryAsync(new LibraryQuery { Favorites = favorites }, default);
            var expected = all.Items.GroupBy(i => i.Status).ToDictionary(g => g.Key, g => g.Count());
            Assert.Equal(expected.OrderBy(p => p.Key), all.StatusCounts.OrderBy(p => p.Key));
            foreach (var (status, count) in expected)
            {
                var narrowed = await client.QueryAsync(new LibraryQuery
                {
                    Favorites = favorites,
                    Status = status
                }, default);
                Assert.Equal(count, narrowed.Items.Length);
                Assert.Equal(all.StatusCounts.OrderBy(p => p.Key), narrowed.StatusCounts.OrderBy(p => p.Key));
            }
        }
        Assert.True((await client.QueryAsync(new LibraryQuery(), default)).StatusCounts.Count > 1,
            "fixture should cover several statuses");
    }
}
