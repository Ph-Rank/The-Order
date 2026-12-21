using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;

namespace TheOrder.WinUI;

internal static class FixtureControls
{
    internal static IEnumerable<T> FixtureElements<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) yield break;
        var pending = new Queue<DependencyObject>();
        pending.Enqueue(root);
        for (int count = 0; count < 2000 && pending.TryDequeue(out var node); count++)
        {
            if (node is T item) yield return item;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                pending.Enqueue(VisualTreeHelper.GetChild(node, i));
        }
    }

    internal static T FixtureControl<T>(DependencyObject? root, string id) where T : FrameworkElement
        => FixtureElements<T>(root).Single(x => AutomationProperties.GetAutomationId(x) == id);

    internal static T Named<T>(FrameworkElement scope, string name) where T : FrameworkElement =>
        scope.FindName(name) as T ?? throw new InvalidOperationException("Missing test element: " + name);

    internal static async Task UntilAsync(Func<bool> done, string state)
    {
        for (var attempt = 0; attempt < 160; attempt++)
        {
            if (done()) return;
            await Task.Delay(25);
        }
        throw new InvalidOperationException("Discovery timed out: " + state);
    }
}
