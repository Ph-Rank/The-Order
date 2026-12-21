using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TheOrder.Application;
using TheOrder.Domain;
using Xunit;
using Xunit.Abstractions;

namespace TheOrder.Tests;

public sealed class ApplicationProjectionTests(ITestOutputHelper output)
{
    // Normally a small functional regression. The opt-in samples exercise the same public
    // calls with synthetic fixtures and no network, disk cache or production credentials.
    [Fact]
    public async Task SyncAndStatisticsKeepLibraryOrderAndTotalsAcrossPages()
    {
        bool measure = Environment.GetEnvironmentVariable("THE_ORDER_PROJECTION_BENCHMARK") == "1";
        foreach (int size in measure ? new[] { 1000, 10000 } : new[] { 125 })
        {
            var fixture = new PersonalSyncTests.Fixture();
            await fixture.Login();
            var original = fixture.Library.Entries.Single();
            fixture.Library.Entries = [.. Enumerable.Range(1, size).Select(i =>
            {
                string id = i.ToString(CultureInfo.InvariantCulture);
                return original with { Id = id, Metadata = original.Metadata! with { Id = id },
                    TotalPlaySeconds = 300, PlayCount = 1, Sessions = [new("session-" + id,
                        "2026-01-01T23:58:00Z", "2026-01-02T00:03:00Z", 300)] };
            })];
            // Reverse cloud order. Indexing an association by position would yield wrong values.
            var times = fixture.Library.Entries.Reverse().Select(e =>
                new CloudPlaytime(e.Id, long.Parse(e.Id, CultureInfo.InvariantCulture))).ToImmutableArray();
            fixture.Cloud.TimePages = cursor =>
            {
                int offset = cursor is null ? 0 : int.Parse(cursor, CultureInfo.InvariantCulture);
                int end = Math.Min(offset + 100, size);
                return new(times.Slice(offset, end - offset), end == size
                    ? null
                    : end.ToString(CultureInfo.InvariantCulture), end < size);
            };
            var state = await fixture.State();
            await fixture.Storage.SaveAsync(state with
            {
                Imported = [.. times.Select(t => new ImportedPersonalFacts(t.WorkId, t.Minutes))],
                Works = [.. times.Select(t => new SyncWorkCheckpoint(t.WorkId, t.WorkId, 300, t.Minutes,
                    t.Minutes, "planned", null, null, [], "2026-01-02T00:05:00Z"))]
            }, default);
            var settings = new PersonalSyncSettings(Playtime: PersonalSyncDirection.Import);
            var request = new StatisticsRequest(fixture.Library.Entries, StatisticsPeriod.Last7Days,
                new DateOnly(2026, 1, 3), TimeZoneInfo.Utc);
            await Sample("sync-preview", async () =>
            {
                var preview = await fixture.Sync.PreviewAsync(settings, default);
                Assert.Equal(size, preview.Rows.Length);
                Assert.Equal("1", preview.Rows[0].WorkId);
                Assert.Equal(1L, preview.Rows[0].Import!.Minutes);
                Assert.Equal((long)size, preview.Rows[^1].Import!.Minutes);
                Assert.Equal(0, fixture.Cloud.Writes);
            });
            await Sample("statistics", () =>
            {
                var result = StatisticsDashboardBuilder.Build(request);
                Assert.Equal(size * 300L, result.PeriodSeconds);
                Assert.Equal(2, result.ActiveDays);
                Assert.Equal(size, result.Games.Length);
                Assert.Equal(size, result.SessionTimeline.Buckets.Sum(b => b.Sessions.Length));
                return Task.CompletedTask;
            });

            async Task Sample(string name, Func<Task> action)
            {
                await action();
                if (!measure) return;
                var samples = new List<(double Milliseconds, long Bytes)>();
                for (int i = 0; i < 11; i++)
                {
                    long before = GC.GetTotalAllocatedBytes(true);
                    var start = Stopwatch.GetTimestamp();
                    await action();
                    samples.Add((Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                        GC.GetTotalAllocatedBytes(true) - before));
                }
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    name,
                    size,
                    milliseconds = samples.Select(x => x.Milliseconds),
                    allocatedBytes = samples.Select(x => x.Bytes)
                }));
            }
        }
    }
}
