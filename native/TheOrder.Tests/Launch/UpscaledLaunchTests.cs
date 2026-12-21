using TheOrder.Application;
using TheOrder.Domain;
using Xunit;

namespace TheOrder.Tests;

public sealed class UpscaledLaunchTests
{
    private static readonly FilesystemIdentity File = new("volume", "game");
    private static readonly ProcessIdentity Direct = new(1, 12, @"C:\owned\game\game.exe", File);

    [Fact]
    public void TargetRequiresTheSameConfirmedLaunchAndFileIdentity()
    {
        var state = Running(Direct);
        var operation = state.Snapshot!.OperationId;
        Assert.Equal(Direct, UpscaledLaunchTarget.Confirmed(state, operation));
        Assert.Null(UpscaledLaunchTarget.Confirmed(state, Guid.NewGuid()));
        Assert.Null(UpscaledLaunchTarget.Confirmed(state with { Tracking = ProcessTrackingState.Attaching },
            operation));
        Assert.Null(UpscaledLaunchTarget.Confirmed(state with { Outcome = LaunchOutcome.AlreadyRunning }, operation));
        Assert.Null(UpscaledLaunchTarget.Confirmed(state with
        {
            Current = Direct with { ImageIdentity = new("volume", "replaced") }
        }, operation));
    }

    [Fact]
    public void WrapperWindowsAreSkippedAndAConfirmedChildMustBelongToTheInstall()
    {
        var wrapper = Direct with { ImagePath = @"C:\tools\LEProc.exe" };
        var state = Running(wrapper);
        var operation = state.Snapshot!.OperationId;
        Assert.Null(UpscaledLaunchTarget.Confirmed(state, operation));
        var child = Direct with { Pid = 2, CreationFileTime = 13 };
        Assert.Equal(child, UpscaledLaunchTarget.Confirmed(state with { Current = child }, operation));
        Assert.Null(UpscaledLaunchTarget.Confirmed(state with
        {
            Current = child with { ImagePath = @"C:\owned\other.exe" }
        }, operation));
        Assert.Null(UpscaledLaunchTarget.Confirmed(state with
        {
            Current = child with { ImagePath = @"C:\owned\game\helper.exe" }
        }, operation));
    }

    private static LaunchStatus Running(ProcessIdentity initial)
    {
        var game = new GameLaunchIdentity(Guid.NewGuid(), 1, "test");
        var installation = new Installation("install", @"C:\owned\game", Direct.ImagePath, []);
        var folder = new PathObservation(installation.Folder, installation.Folder, installation.Folder,
            new("volume", "folder"), true, false, 0);
        var exe = new PathObservation(Direct.ImagePath, Direct.ImagePath, Direct.ImagePath, File, false, false, 0);
        var snapshot = new LaunchSnapshot(Guid.NewGuid(), 1, game, installation, null, folder, exe, folder, false);
        return new(LaunchOutcome.Started, ProcessTrackingState.RunningConfirmed, snapshot, initial, initial, "");
    }
}
