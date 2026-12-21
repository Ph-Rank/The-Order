using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;

namespace TheOrder.WinUI.Views;

internal sealed partial class GameToolsView
{
    internal async Task ShowDialogAsync(FrameworkElement viewport, Action cancel)
    {
        var content = new Grid { RowSpacing = 14 };
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var heading = new Grid { ColumnSpacing = 12, Margin = new Thickness(24, 16, 16, 0) };
        heading.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = new TextBlock
        {
            Text = details.Entry.Name,
            FontSize = 20,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(title, details.Entry.Name);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        var dismiss = new Button
        {
            Content = new FontIcon { Glyph = "\uE8BB", FontSize = 12 },
            Width = 32,
            Height = 32,
            Padding = new Thickness(8),
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SubtleButtonStyle"],
            VerticalAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetName(dismiss, "关闭游戏工具");
        AutomationProperties.SetAutomationId(dismiss, "CloseGameTools");
        ToolTipService.SetToolTip(dismiss, "关闭 · Esc");
        heading.Children.Add(title);
        Grid.SetColumn(dismiss, 1);
        heading.Children.Add(dismiss);
        Margin = new Thickness(24, 0, 24, 14);
        Notice.Margin = new Thickness(24, 0, 24, 12);
        content.Children.Add(heading);
        Grid.SetRow(this, 1);
        content.Children.Add(this);
        Grid.SetRow(Notice, 2);
        content.Children.Add(Notice);
        var dialog = new ContentDialog
        {
            XamlRoot = shell.DialogOwner.XamlRoot,
            RequestedTheme = shell.DialogOwner.ActualTheme,
            TitleTemplate = null,
            Content = content,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(dialog, details.Entry.Name + " · 游戏工具");
        dismiss.Click += (_, _) => dialog.Hide();
        dialog.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Escape) return;
            args.Handled = true;
            dialog.Hide();
        };
        dialog.Resources["ContentDialogMaxWidth"] = 1060d;
        // The title is already inside our finite reading grid. The stock empty
        // title still reserves a text line and margin above ContentScrollViewer's
        // clipped viewport, hiding the final step even at its own scroll limit.
        dialog.Resources["ContentDialogTitleMargin"] = new Thickness(0);
        dialog.Resources["ContentDialogPadding"] = new Thickness(0);
        void Fit()
        {
            content.Width = Math.Max(0, Math.Min(1040, viewport.ActualWidth - 32));
            content.Height = Math.Max(0, Math.Min(740, viewport.ActualHeight - 28));
        }
        Fit();
        void OnDialogViewportChanged(object sender, SizeChangedEventArgs args) => Fit();
        viewport.SizeChanged += OnDialogViewportChanged;
        dialog.Closing += (_, _) => cancel();
        dialog.Opened += async (_, _) =>
        {
            dismiss.Focus(FocusState.Programmatic);
            await PrepareReadingAsync();
        };
        try
        {
            RefreshAssistant();
            await Task.WhenAll(dialog.ShowInShellAsync(), RefreshTimeAsync());
        }
        finally
        {
            viewport.SizeChanged -= OnDialogViewportChanged;
        }
    }
}
