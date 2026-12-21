using System.Runtime.CompilerServices;
using TheOrder.WinUI;
using Xunit;

namespace TheOrder.Tests;

public sealed class PerformanceObservationTests
{
    [Fact]
    public void LargeDiagnosticInventoryDoesNotRootPastUiObjects()
    {
        var inventory = new PerformanceWeakObservation();
        var active = new object();
        inventory.Observe(active, "active");
        inventory.Observe(active, "active");
        var weak = AddDiscardedObjects(inventory);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weak.TryGetTarget(out _));
        Assert.Equal(new Dictionary<string, int> { ["active"] = 1 }, inventory.Counts());
        GC.KeepAlive(active);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<object> AddDiscardedObjects(PerformanceWeakObservation inventory)
    {
        var first = new object();
        var weak = new WeakReference<object>(first);
        inventory.Observe(first, "discarded");
        for (int i = 0; i < 100000; i++) inventory.Observe(new object(), "discarded");
        return weak;
    }
}
