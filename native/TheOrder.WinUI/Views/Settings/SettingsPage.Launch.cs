namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage
{
    private async void OnSaveLaunchDefaults(object sender, RoutedEventArgs e)
    {
        await Settings.LaunchDefaults.SaveAsync();
        if (!Settings.LaunchDefaults.HasChanges) return;
        if (Settings.LaunchDefaults.LocaleEmulatorEnabled &&
            string.IsNullOrWhiteSpace(Settings.LaunchDefaults.LocaleEmulatorPath))
            GlobalLocaleToolSection.IsExpanded = true;
        if (Settings.LaunchDefaults.MagpieEnabled && string.IsNullOrWhiteSpace(Settings.LaunchDefaults.MagpiePath))
            GlobalMagpieToolSection.IsExpanded = true;
    }

    private void OnCancelLaunchDefaults(object sender, RoutedEventArgs e) => Settings.LaunchDefaults.Cancel();

    private async void OnChooseGlobalLocale(object sender, RoutedEventArgs e) => await ChooseGlobalHelper(true);

    private async void OnChooseGlobalMagpie(object sender, RoutedEventArgs e) => await ChooseGlobalHelper(false);

    private async Task ChooseGlobalHelper(bool locale)
    {
        if (!Settings.LaunchDefaults.CanChange) return;
        await shell.RunPageActionAsync(async () =>
        {
            var path = await shell.PickFile(".exe");
            if (path is null || !IsLoaded || !Settings.LaunchDefaults.CanChange) return;
            if (locale)
                Settings.LaunchDefaults.LocaleEmulatorPath = path;
            else Settings.LaunchDefaults.MagpiePath = path;
        });
    }
}
