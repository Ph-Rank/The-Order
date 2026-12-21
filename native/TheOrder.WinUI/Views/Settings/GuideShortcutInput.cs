using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using TheOrder.Platform.Windows;
using Windows.System;

namespace TheOrder.WinUI.Views;

public sealed class GuideShortcutInput : UserControl
{
    private readonly Button record = new() { MinWidth = 72, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button reset = new() { Content = "恢复默认" };
    private readonly TextBlock status = new()
    {
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed
    };
    private readonly Func<int, Task> apply;
    private bool recording, applying;

    public int Value { get; private set; }

    public GuideShortcutInput(int value, Func<int, Task> apply)
    {
        this.apply = apply;
        Value = value;
        var root = new Grid { ColumnSpacing = 12, RowSpacing = 6 };
        root.DefineColumns(ResponsiveGrid.Star, GridLength.Auto);
        root.DefineRows(GridLength.Auto, GridLength.Auto);
        Content = root;
        AutomationProperties.SetAutomationId(this, "GuideShortcutInput");
        root.Children.Add(new TextBlock
        {
            Text = "显示与隐藏快捷键",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        var row = new TagFlowPanel
        {
            HorizontalSpacing = 8,
            VerticalSpacing = 6,
            MaxWidth = 224,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(record, "RecordGuideShortcut");
        ToolTipService.SetToolTip(record, "点击后按下单键或组合键；Esc 取消。默认 J。");
        record.Click += (_, _) => BeginRecording();
        record.PreviewKeyDown += async (_, e) =>
        {
            if (!recording) return;
            if (e.Key is VirtualKey.Escape or VirtualKey.Tab)
            {
                Cancel();
                e.Handled = e.Key == VirtualKey.Escape;
                return;
            }
            e.Handled = true;
            if (e.Key is VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu
                or VirtualKey.LeftControl or VirtualKey.RightControl or VirtualKey.LeftShift or VirtualKey.RightShift
                or VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.LeftWindows or VirtualKey.RightWindows)
                return;
            if (Keyboard.IsDown(VirtualKey.LeftWindows) || Keyboard.IsDown(VirtualKey.RightWindows))
            {
                Reject();
                return;
            }
            int modifiers = (Keyboard.IsDown(VirtualKey.Menu) ? 1 : 0)
                | (Keyboard.IsDown(VirtualKey.Control) ? 2 : 0)
                | (Keyboard.IsDown(VirtualKey.Shift) ? 4 : 0);
            await RecordAsync((int)e.Key, modifiers);
        };
        record.ProcessKeyboardAccelerators += (_, e) =>
        {
            if (recording) e.Handled = true;
        };
        record.LostFocus += (_, _) => Cancel();
        row.Children.Add(record);
        reset.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SubtleButtonStyle"];
        AutomationProperties.SetAutomationId(reset, "ResetGuideShortcut");
        reset.Click += async (_, _) => await ApplyAsync(WindowsGuideHotkeys.DefaultKey);
        row.Children.Add(reset);
        Grid.SetColumn(row, 1);
        root.Children.Add(row);
        Grid.SetRow(status, 1);
        Grid.SetColumnSpan(status, 2);
        AutomationProperties.SetAutomationId(status, "GuideShortcutStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        root.Children.Add(status);
        Refresh();
    }

    private void Refresh()
    {
        var label = WindowsGuideHotkeys.Label(Value);
        record.Content = recording ? "请按快捷键…" : label;
        AutomationProperties.SetName(record, recording ? "请按快捷键" : $"录入攻略快捷键，当前 {label}");
        if (Value == WindowsGuideHotkeys.DefaultKey && reset.FocusState != FocusState.Unfocused)
            record.Focus(FocusState.Programmatic);
        reset.Visibility = Value == WindowsGuideHotkeys.DefaultKey ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Cancel()
    {
        if (!recording) return;
        recording = false;
        ShowStatus("");
        Refresh();
    }

    private void Reject() => ShowStatus("请选择字母、数字、F1–F11 或符号键，可搭配 Ctrl、Shift、Alt。");

    internal void BeginRecording()
    {
        if (!IsEnabled || applying) return;
        recording = true;
        ShowStatus("");
        record.Focus(FocusState.Programmatic);
        Refresh();
    }

    internal Task RecordAsync(int key, int modifiers)
    {
        if (!recording) return Task.CompletedTask;
        int next = key | (modifiers << 16);
        if (WindowsGuideHotkeys.IsSupported(next)) return ApplyAsync(next);
        Reject();
        return Task.CompletedTask;
    }

    private async Task ApplyAsync(int next)
    {
        if (!IsEnabled || applying) return;
        Cancel();
        ShowStatus("");
        if (next == Value) return;
        applying = true;
        try
        {
            await apply(next);
        }
        finally
        {
            applying = false;
        }
    }

    internal void ShowValue(int value)
    {
        Value = value;
        Refresh();
    }

    internal void ShowStatus(string message)
    {
        status.Text = message;
        status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal object Evidence => new
    {
        value = Value,
        label = WindowsGuideHotkeys.Label(Value),
        recording,
        error = status.Visibility == Visibility.Visible,
        status = status.Text,
        reset = reset.Visibility == Visibility.Visible
    };
}
