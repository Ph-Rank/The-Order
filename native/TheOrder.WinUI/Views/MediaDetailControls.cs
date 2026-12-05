using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TheOrder.WinUI.Views;

internal static class MediaDetailControls
{
    internal static TextBlock Text(double size, string value = "") => new()
    {
        Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
    };

    internal static Button Button(string value) => new()
    {
        Content = value, CornerRadius = new(6), MinHeight = 32, HorizontalAlignment = HorizontalAlignment.Left
    };

    internal static SmoothExpander Expand(string heading) => new()
    {
        Header = heading, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
}
