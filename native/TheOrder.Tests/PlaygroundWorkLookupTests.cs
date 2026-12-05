using TheOrder.Application;
using TheOrder.Application.Playground;
using TheOrder.Domain;
using Xunit;

namespace TheOrder.Tests;

public sealed class PlaygroundWorkLookupTests
{
    [Fact]
    public void LossyEscapedHistoricalIdsKeepFirstMatchingEvidenceInLibraryOrder()
    {
        var original = TheOrder.Performance.Program.Dataset(1)[0] with { Id = "old\uD800" };
        var replacement = original with { Id = "old\uFFFD" };
        var key = PlaygroundService.WorkKeyFor(original);
        Assert.Equal(key, PlaygroundService.WorkKeyFor(replacement));
        var snapshot = new LibrarySnapshot([original, replacement], LibraryRecovery.Main);
        Assert.Same(original, PlaygroundService.FindWork(snapshot, key));
        Assert.Same(replacement, PlaygroundService.FindWork(snapshot with { Entries = [original with { Metadata = null }, replacement] }, key));
    }

    [Fact]
    public void LookupRequiresTheExactKeyFromTheCurrentSnapshot()
    {
        var entry = TheOrder.Performance.Program.Dataset(2)[1] with { Id = "游戏%2F|a/b" };
        var linked = PlaygroundService.WorkKeyFor(entry);
        var unlinked = entry with { Metadata = null };
        var old = new LibrarySnapshot([entry], LibraryRecovery.Main);
        var current = old with { Entries = [unlinked] };
        Assert.Same(entry, PlaygroundService.FindWork(old, linked));
        Assert.Same(unlinked, PlaygroundService.FindWork(current, PlaygroundService.WorkKeyFor(unlinked)));
        Assert.Null(PlaygroundService.FindWork(current, linked));
        Assert.Null(PlaygroundService.FindWork(old, linked.Replace("%2F", "%2f", StringComparison.Ordinal)));
        Assert.Null(PlaygroundService.FindWork(old, linked[..linked.IndexOf('|')]));
        Assert.Null(PlaygroundService.FindWork(old, "untrusted"));
        var relinked = entry with { Metadata = entry.Metadata! with { References = [new("vndb", "v1", null)] } };
        Assert.Null(PlaygroundService.FindWork(old with { Entries = [relinked] }, linked));
    }
}
