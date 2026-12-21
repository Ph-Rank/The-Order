using System.ComponentModel;

namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage
{

    private async void OnReadBangumiLibrary(object sender, RoutedEventArgs e)
    {
        await shell.Collections.PreviewSiteLibraryAsync(TheOrder.Application.CollectionSite.Bangumi);
    }

    private async void OnReadVndbLibrary(object sender, RoutedEventArgs e)
    {
        await shell.Collections.PreviewSiteLibraryAsync(TheOrder.Application.CollectionSite.Vndb);
    }

    private async void OnImportNextMoeRatings(object sender, RoutedEventArgs e)
    {
        await shell.Collections.ImportNextMoeRatingsAsync();
    }

    private async void OnWriteCollections(object sender, RoutedEventArgs e)
    {
        WriteCollectionsButton.IsEnabled = false;
        try
        {
            await shell.Collections.WriteLibraryCollectionsAsync();
        }
        finally
        {
            WriteCollectionsButton.IsEnabled = true;
        }
    }

    private void OnNextMoeState(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName)) return;
        SynchronizeNextMoe();
    }

    private void SynchronizeNextMoe()
    {
        synchronizing = true;
        NextMoeAccessChoice.OptionIndex = Settings.NextMoe.AccessMode;
        ApiKeyPanel.IsExpanded = Settings.NextMoe.AccessMode == 2;
        synchronizing = false;
    }

    private async void OnNextMoeAccess(object sender, SelectionChangedEventArgs e)
    {
        if (synchronizing || !IsLoaded || NextMoeAccessChoice.OptionIndex < 0) return;
        var selected = NextMoeAccessChoice.OptionIndex;
        if (selected == 2 && !Online.HasCredential)
        {
            ApiKeyPanel.IsExpanded = true;
            editingCredential = true;
            SynchronizeCredential();
            return;
        }
        await Settings.NextMoe.SelectModeAsync(selected);
        SynchronizeNextMoe();
    }

    private async void OnNextMoeLogin(object sender, RoutedEventArgs e) => await Settings.NextMoe.LoginAsync();

    private async void OnNextMoeLogout(object sender, RoutedEventArgs e) => await Settings.NextMoe.LogoutAsync();

    private async void OnRecoverLogin(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "重置无法读取的本机登录",
            Content = "只重置本机登录状态，随后可以重新授权。原 API Key、书架和账号同步记录保留，不修改云端数据。",
            PrimaryButtonText = "重置本机登录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowInShellAsync() == ContentDialogResult.Primary)
            await Settings.NextMoe.RecoverLoginAsync();
    }

    private void OnCancelNextMoe(object sender, RoutedEventArgs e) => Settings.NextMoe.Cancel();
}
