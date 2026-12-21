using TheOrder.Domain;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;
using static TheOrder.WinUI.FixtureControls;

namespace TheOrder.WinUI;

internal sealed class LaunchConfirmationFixture(MainWindow shell, FilesViewModel files)
{
    // The existing diagnostic controller admits this only in an explicit Test profile.
    // A non-executable marker is reviewed, never launched or passed to a shell.
    internal async Task<object> VerifyAsync()
    {
        if (Program.Profile is not { Manifest.ProfileKind: NativeProfileKind.Test } profile)
            throw new InvalidOperationException("Isolated Test required");
        var game = shell.CurrentLibrary?.Entries.FirstOrDefault(e => !e.Installations.IsEmpty)
            ?? throw new InvalidOperationException("Synthetic installation required");
        var folder = Path.GetFullPath(game.Installations[0].Folder);
        if (!PathObservation.Within(folder, Path.GetFullPath(profile.Root)))
            throw new InvalidOperationException("Only Test-owned installation folders are allowed");
        var executable = Path.Combine(folder, "the-order-confirmation-marker.exe");
        if (File.Exists(executable))
            throw new InvalidOperationException("Test marker already exists");
        await File.WriteAllTextAsync(executable, "Non-executable launch-confirmation fixture. Never execute.");
        await shell.Navigate(WorkspacePage.Details, game.Id);
        await shell.Games.Launch.OpenAsync(game.Id);
        await shell.Games.OpenLaunchSettingsAsync(game.Id);
        files.Draft!.Executable = executable;
        VisualTree.Invoke(SaveButton());
        await files.SaveAsync();
        await Until(() => !files.HasDraft);
        await shell.Navigate(WorkspacePage.Details, game.Id);
        await Until(() => shell.Games.Launch.CanConfirm && !shell.Games.Launch.Message.StartsWith("正在核对", StringComparison.Ordinal));
        await shell.Games.ConfirmLaunchPositionAsync();
        await Until(() => shell.Games.Launch.CanLaunch);

        await shell.Games.OpenLaunchSettingsAsync(game.Id);
        files.Draft!.MuteMode = (int)LaunchOverride.Enabled;
        VisualTree.Invoke(SaveButton());
        await files.SaveAsync();
        await Until(() => !files.HasDraft);
        await shell.Navigate(WorkspacePage.Details, game.Id);
        await Until(() => shell.Games.Launch.CanConfirm && !shell.Games.Launch.Message.StartsWith("正在核对", StringComparison.Ordinal));
        await Task.Delay(100);
        var confirm = FixtureControl<Button>(shell.DetailsPage, "ConfirmLaunchPosition");
        if (!confirm.IsEnabled || confirm.Visibility != Microsoft.UI.Xaml.Visibility.Visible)
            throw new InvalidOperationException("Saved settings did not expose fresh position review");
        VisualTree.Invoke(confirm);
        await Until(() => shell.Games.Launch.CanLaunch);
        var positions = await new IsolatedLaunchPositionStore(profile.Configuration()).ReadAsync(default);
        var saved = positions.Single(p => p.GameId == game.Id && p.InstallationId == game.Installations[0].Id);
        if (saved.Compatibility?.MuteInBackground != true || shell.Games.Launch.Runtime.ProcessCreated)
            throw new InvalidOperationException(
                "Confirmation did not persist the reviewed settings without starting a process");
        return new
        {
            savedFileSettings = true,
            refreshedBeforeConfirm = true,
            confirmedNativeButton = true,
            persisted = true,
            noProcessCreated = true
        };

        Button SaveButton() => FixtureControl<Button>(shell.InstallationsPage, "SaveInstallation");
        async Task Until(Func<bool> done,
            [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(done))] string condition = "")
        {
            for (var i = 0; i < 100; i++)
            {
                if (done()) return;
                await Task.Delay(50);
            }
            throw new InvalidOperationException(
                $"Launch confirmation Test timed out: {condition}; {shell.Games.Launch.Message}; {shell.Games.Launch.Availability}; busy={shell.Games.Launch.Busy}; confirm={shell.Games.Launch.CanConfirm}; launch={shell.Games.Launch.CanLaunch}");
        }
    }
}
