using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class DetailsPage
{
    private async Task ChangeCoverAsync(bool restore)
    {
        if (!await shell.ResolveUnsavedAsync() || ViewModel.Draft?.Source is not { } details) return;
        string? path = restore ? null : await shell.PickFile(".png", ".jpg", ".jpeg");
        if (!restore && path is null) return;
        if (!shell.CommandsBlocked && ReferenceEquals(ViewModel.Draft?.Source, details))
            await files.ChangeCoverAsync(details, path);
    }

    private async Task ChangePersonalBannerAsync(bool restore)
    {
        if (shell.CommandsBlocked || !ViewModel.CanEdit || !await shell.ResolveUnsavedAsync() ||
            ViewModel.Draft?.Source is not { } details)
            return;
        var path = restore ? null : await shell.PickFile(".png", ".jpg", ".jpeg", ".webp");
        if (!restore && path is null) return;
        if (shell.CommandsBlocked || !ViewModel.CanEdit || ViewModel.Draft?.Source.Id != details.Id)
            return;
        var result = await ViewModel.ApplyLibraryChangeAsync(cancellation =>
            PersonalBannerClient.SaveAsync(personalBanners, details.Id, path, cancellation), details.Id);
        if (result.IsCommitted) RefreshPersonalBanner(details.Id);
    }

    private async Task ChooseWorkCoverAsync()
    {
        if (shell.CommandsBlocked || !await shell.ResolveUnsavedAsync() || ViewModel.Draft?.Source is not { } details)
            return;
        // Close/cancel drains the whole operation, including network, dialog and transaction.
        await ViewModel.ApplyLibraryChangeAsync(async cancellation =>
        {
            try
            {
                var options = await coverSelection.LoadAsync(details, cancellation);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, options.Auth.Changed);
                stop.Token.ThrowIfCancellationRequested();
                if (shell.CommandsBlocked) return new(ClientOutcome.Cancelled, UiText.Get("封面选择已取消。"));
                var dialog = new CoverSelectionDialog(options, Images)
                {
                    XamlRoot = shell.DialogOwner.XamlRoot,
                    RequestedTheme = shell.DialogOwner.ActualTheme
                };
                if (await dialog.ShowInShellAsync(stop.Token) != ContentDialogResult.Primary)
                    return new(ClientOutcome.Cancelled, UiText.Get("封面选择已取消，原封面保留。"));
                stop.Token.ThrowIfCancellationRequested();
                return await coverSelection.SaveAsync(options, dialog.SelectedCoverId, stop.Token);
            }
            catch (OnlineException e)
            {
                return new(ClientOutcome.ValidationFailure, e.Message);
            }
        }, details.Id);
    }
}
