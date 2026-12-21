using System.Runtime.CompilerServices;

namespace TheOrder.WinUI;

// Diagnostic ownership inventory: the inventory never keeps an observed UI object alive.
internal sealed class PerformanceWeakObservation
{
    private readonly ConditionalWeakTable<object, string> observed = new();

    public void Observe(object value, string kind) => observed.GetValue(value, _ => kind);

    public Dictionary<string, int> Counts() => observed.GroupBy(pair => pair.Value)
        .ToDictionary(group => group.Key, group => group.Count());
}
