namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage
{
    private async void OnBangumiQuickLogin(object sender, RoutedEventArgs e)
    {
        CloseTokenEditor(BangumiEditor, BangumiToken);
        await Settings.Bangumi.SignInAsync();
    }

    private void OnBangumiAuthorize(object sender, RoutedEventArgs e)
    {
        BangumiEditor.Visibility = Visibility.Visible;
        BangumiToken.Focus(FocusState.Programmatic);
    }

    private async void OnBangumiSave(object sender, RoutedEventArgs e)
    {
        var token = BangumiToken.Password;
        BangumiToken.Password = "";
        if (await Settings.Bangumi.SaveAsync(token) && IsLoaded && Settings.Bangumi.HasAuthorization &&
            !Settings.Bangumi.Access.Rejected)
            BangumiEditor.Visibility = Visibility.Collapsed;
    }

    private void OnBangumiCancelEditor(object sender, RoutedEventArgs e)
    {
        Settings.Bangumi.Cancel();
        CloseTokenEditor(BangumiEditor, BangumiToken);
    }

    private async void OnBangumiTest(object sender, RoutedEventArgs e) => await Settings.Bangumi.TestAsync();

    private async void OnBangumiRemove(object sender, RoutedEventArgs e)
    {
        CloseTokenEditor(BangumiEditor, BangumiToken);
        await Settings.Bangumi.ClearAsync();
    }

    private void OnBangumiCancel(object sender, RoutedEventArgs e) => Settings.Bangumi.Cancel();
}
