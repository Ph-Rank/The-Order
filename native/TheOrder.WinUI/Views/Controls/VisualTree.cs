using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;

namespace TheOrder.WinUI.Views;

internal static class VisualTree
{
    internal static void Invoke(Button button)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
        if (!button.IsEnabled || peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            throw new InvalidOperationException("Missing or disabled button action: " + button.Name);
        try
        {
            invoke.Invoke();
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            throw new InvalidOperationException("Could not invoke " + AutomationProperties
                .GetAutomationId(button), error);
        }
    }

    // First match in template order. Scroll handlers can stop without materializing siblings.
    internal static T? Find<T>(DependencyObject? node, string? name = null) where T : FrameworkElement
    {
        if (node is null) return null;
        if (node is T element && (name is null || element.Name == name)) return element;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (Find<T>(VisualTreeHelper.GetChild(node, i), name) is { } match) return match;
        return null;
    }

    internal static IEnumerable<FrameworkElement> Descendants(DependencyObject root)
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (node != root && node is FrameworkElement child) yield return child;
            for (int i = VisualTreeHelper.GetChildrenCount(node) - 1; i >= 0; i--)
                pending.Push(VisualTreeHelper.GetChild(node, i));
        }
    }

    // Keep both artwork checks on the same half-DIP tolerance and evidence schema.
    internal static (int overlaps, bool inside,
        object texts) MeasureText(FrameworkElement root, Func<TextBlock, bool>? include = null)
    {
        var texts = Descendants(root).OfType<TextBlock>()
            .Where(t => t.ActualWidth > 0 && t.ActualHeight > 0 && (include is null || include(t)))
            .Select(t =>
            {
                var p = t.TransformToVisual(root).TransformPoint(default);
                return new { text = t.Text, x = p.X, y = p.Y, width = t.ActualWidth, height = t.ActualHeight };
            }).ToArray();
        int overlaps = 0;
        for (int a = 0; a < texts.Length; a++)
            for (int b = a + 1; b < texts.Length; b++)
                if (Math.Min(texts[a].x + texts[a].width, texts[b].x + texts[b].width) - Math
                    .Max(texts[a].x, texts[b].x) > .5 &&
                    Math.Min(texts[a].y + texts[a].height, texts[b].y + texts[b].height) - Math
                        .Max(texts[a].y, texts[b].y) > .5)
                    overlaps++;
        bool inside = texts.All(t => t.x >= -.5 && t.y >= -.5 && t.x + t.width <= root.ActualWidth + .5 &&
            t.y + t.height <= root.ActualHeight + .5);
        return (overlaps, inside, texts);
    }
}
