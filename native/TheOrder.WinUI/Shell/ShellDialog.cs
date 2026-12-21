using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;

namespace TheOrder.WinUI;

internal static class ShellDialog
{
    // Destructive actions default to cancellation. The caller owns any secondary
    // action, cancellation hook and validation after awaiting the user's decision.
    internal static ContentDialog Confirmation(this FrameworkElement owner, string title, object content,
        string primary, string close = "取消", ContentDialogButton defaultButton = ContentDialogButton.Close) => new()
        {
            XamlRoot = owner.XamlRoot,
            RequestedTheme = owner.ActualTheme,
            Title = title,
            Content = content,
            PrimaryButtonText = primary,
            CloseButtonText = close,
            DefaultButton = defaultButton
        };

    internal static async Task<ContentDialogResult> ShowInShellAsync(this ContentDialog dialog,
        CancellationToken cancellation = default)
    {
        if (cancellation.IsCancellationRequested) return ContentDialogResult.None;
        var xamlRoot = dialog.XamlRoot;
        if (xamlRoot?.Content is not FrameworkElement root || root.FindName("DialogLayer") is not Grid host)
            return await dialog.ShowAsync();

        // WinUI admits one dialog per root. An overlapping command must never
        // count as consent or queue a stale prompt for after the first decision.
        if (host.Children.Count != 0) return ContentDialogResult.None;
        var dispatcher = host.DispatcherQueue;
        using var stop = cancellation.Register(() => dispatcher.TryEnqueue(() =>
        {
            if (host.Children.Contains(dialog)) dialog.Hide();
        }));

        // Keep both the scrim and the dialog inside the row below the native caption.
        // The WinUI dialog still owns its keyboard focus, closing and command result.
        var returnFocus = FocusManager.GetFocusedElement(xamlRoot) as Control;
        dialog.TabFocusNavigation = KeyboardNavigationMode.Cycle;
        dialog.Opened += OnOpened;
        host.Visibility = Visibility.Visible;
        host.Children.Add(dialog);
        try
        {
            return await dialog.ShowAsync(ContentDialogPlacement.InPlace);
        }
        finally
        {
            dialog.Opened -= OnOpened;
            host.Children.Remove(dialog);
            if (host.Children.Count == 0)
            {
                host.Visibility = Visibility.Collapsed;
                if (returnFocus?.IsLoaded == true) returnFocus.Focus(FocusState.Programmatic);
            }
        }

        void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
        {
            host.DispatcherQueue.TryEnqueue(() =>
            {
                if (!host.Children.Contains(sender)) return;
                for (var node = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject; node is not null; node =
                    VisualTreeHelper.GetParent(node))
                    if (ReferenceEquals(node, sender)) return;
                if (FocusManager.FindFirstFocusableElement(sender) is Control first)
                    first.Focus(FocusState.Programmatic);
            });
        }
    }

    internal static ContentDialog ReadingDialog(this FrameworkElement root, string title, UIElement content)
        => new()
        {
            XamlRoot = root.XamlRoot,
            RequestedTheme = root.ActualTheme,
            Title = title,
            Content = new ScrollViewer
            {
                Content = content,
                MaxHeight = 550,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            },
            CloseButtonText = "关闭"
        };

    internal static TextBlock Label(string text, double size = 14) => new()
    {
        Text = text,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap
    };

    internal static StackPanel Panel(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    internal static StackPanel SymbolLabel(string glyph, string text) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 8,
        Children =
        {
            new FontIcon { Glyph = glyph, FontSize = 16, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }
        }
    };

    internal static TextBlock DialogHeading(string text) => new()
    {
        Text = text,
        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["PanelTitleStyle"]
    };

    internal static Border DialogSection(params UIElement[] children) => new()
    {
        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SurfaceStyle"],
        Padding = new Thickness(20, 16, 20, 18),
        Child = Panel(children)
    };

    internal static Button ActionButton(string text, Func<Task> action, string? id = null, Func<bool>? canExecute = null)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left };
        if (id is not null) AutomationProperties.SetAutomationId(button, id);
        button.IsEnabled = canExecute?.Invoke() ?? true;
        button.Click += async (_, _) =>
        {
            if (!button.IsEnabled) return;
            button.IsEnabled = false;
            try
            {
                await action();
            }
            finally
            {
                button.IsEnabled = canExecute?.Invoke() ?? true;
            }
        };
        return button;
    }
}
