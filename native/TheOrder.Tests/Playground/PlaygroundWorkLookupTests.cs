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
        var key = PlaygroundWork.WorkKeyFor(original);
        Assert.Equal(key, PlaygroundWork.WorkKeyFor(replacement));
        var snapshot = new LibrarySnapshot([original, replacement], LibraryRecovery.Main);
        Assert.Same(original, PlaygroundWork.FindWork(snapshot, key));
        Assert.Same(replacement, PlaygroundWork.FindWork(snapshot with
        {
            Entries = [original with { Metadata = null }, replacement]
        }, key));
    }

    [Fact]
    public void LookupRequiresTheExactKeyFromTheCurrentSnapshot()
    {
        var entry = TheOrder.Performance.Program.Dataset(2)[1] with { Id = "游戏%2F|a/b" };
        var linked = PlaygroundWork.WorkKeyFor(entry);
        var unlinked = entry with { Metadata = null };
        var old = new LibrarySnapshot([entry], LibraryRecovery.Main);
        var current = old with { Entries = [unlinked] };
        Assert.Same(entry, PlaygroundWork.FindWork(old, linked));
        Assert.Same(unlinked, PlaygroundWork.FindWork(current, PlaygroundWork.WorkKeyFor(unlinked)));
        Assert.Null(PlaygroundWork.FindWork(current, linked));
        Assert.Null(PlaygroundWork.FindWork(old, linked.Replace("%2F", "%2f", StringComparison.Ordinal)));
        Assert.Null(PlaygroundWork.FindWork(old, linked[..linked.IndexOf('|')]));
        Assert.Null(PlaygroundWork.FindWork(old, "untrusted"));
        var relinked = entry with { Metadata = entry.Metadata! with { References = [new("vndb", "v1", null)] } };
        Assert.Null(PlaygroundWork.FindWork(old with { Entries = [relinked] }, linked));
    }
}
