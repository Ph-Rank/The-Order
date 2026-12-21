namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage
{
    private async void OnCloseActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Settings.ExitOnClose is not { } old || CloseActionChoice.OptionIndex < 0 || !CloseActionChoice.IsEnabled)
            return;
        var exit = CloseActionChoice.OptionIndex == 1;
        if (old == exit) return;

        CloseActionChoice.IsEnabled = false;
        try
        {
            ShowCloseAction(await Settings.SaveCloseActionAsync(exit) ? "" : "关闭设置未保存，请重试。");
        }
        finally
        {
            CloseActionChoice.IsEnabled = true;
        }
    }

    private void ShowCloseAction(string message = "")
    {
        CloseActionChoice.OptionIndex = Settings.ExitOnClose == true ? 1 : 0;
        CloseActionStatus.Text = message;
        CloseActionStatus.Visibility = VisibilityFor.Text(message);
    }
}
