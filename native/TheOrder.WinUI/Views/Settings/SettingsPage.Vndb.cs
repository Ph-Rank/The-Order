namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage
{
    private void OnVndbAuthorize(object sender, RoutedEventArgs e)
    {
        VndbEditor.Visibility = Visibility.Visible;
        VndbToken.Focus(FocusState.Programmatic);
    }

    private void OnVndbClose(object sender, RoutedEventArgs e) => CloseTokenEditor(VndbEditor, VndbToken);

    private async void OnVndbSave(object sender, RoutedEventArgs e)
    {
        var token = VndbToken.Password;
        VndbToken.Password = "";
        if (await Settings.Vndb.SaveAsync(token) && IsLoaded)
            CloseTokenEditor(VndbEditor, VndbToken);
    }

    private async void OnVndbTest(object sender, RoutedEventArgs e) => await Settings.Vndb.TestAsync();

    private async void OnVndbRemove(object sender, RoutedEventArgs e)
    {
        CloseTokenEditor(VndbEditor, VndbToken);
        await Settings.Vndb.ClearAsync();
    }
}
