using TheOrder.Platform.Windows;

namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage
{
    private readonly WindowsWalkthroughSessions guides;

    internal GuideShortcutInput? GuideShortcut => GuideShortcutHost.Content as GuideShortcutInput;
    private bool savingGuideSettings, synchronizingGuideSettings;

    private void RefreshGuideSettings()
    {
        if (savingGuideSettings) return;
        GuideShortcutHost.Content ??= new GuideShortcutInput(guides.VirtualKey, ChangeGuideShortcutAsync);
        SynchronizeGuideSettings();
        GuideShortcut?.ShowStatus(guides.CanConfigure ? "" : guides.Message);
    }

    private async void OnGuideEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (!synchronizingGuideSettings && GuideEnabledChoice.IsOn != guides.Enabled)
            await SaveGuideSettingsAsync(GuideEnabledChoice.IsOn, guides.VirtualKey);
    }

    private Task ChangeGuideShortcutAsync(int key) => SaveGuideSettingsAsync(guides.Enabled, key);

    private async Task SaveGuideSettingsAsync(bool enabled, int key)
    {
        if (savingGuideSettings || !guides.CanConfigure || GuideShortcut is not { } shortcut)
            return;
        savingGuideSettings = true;
        GuideEnabledChoice.IsEnabled = false;
        shortcut.ShowStatus("");
        try
        {
            await guides.ConfigureAsync(enabled, key);
        }
        catch (GuideHotkeyUnavailableException error)
        {
            shortcut.ShowStatus(error.Message);
        }
        catch
        {
            shortcut.ShowStatus("游戏内助手设置未保存，请重试。");
        }
        finally
        {
            savingGuideSettings = false;
            SynchronizeGuideSettings();
        }
    }

    private void SynchronizeGuideSettings()
    {
        synchronizingGuideSettings = true;
        try
        {
            GuideEnabledChoice.IsOn = guides.Enabled;
        }
        finally
        {
            synchronizingGuideSettings = false;
        }
        GuideEnabledChoice.IsEnabled = guides.CanConfigure;
        if (GuideShortcut is { } shortcut)
        {
            shortcut.IsEnabled = guides.CanConfigure;
            shortcut.ShowValue(guides.VirtualKey);
        }
    }
}
