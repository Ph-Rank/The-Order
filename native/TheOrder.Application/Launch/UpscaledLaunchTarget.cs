namespace TheOrder.Application;

public static class UpscaledLaunchTarget
{
    public static ProcessIdentity? Confirmed(LaunchStatus status, Guid operation)
    {
        if (!status.ProcessCreated || status.Tracking != ProcessTrackingState.RunningConfirmed ||
            status.Snapshot is not { } snapshot || snapshot.OperationId != operation ||
            status.Current is not { Pid: > 0, CreationFileTime: > 0, ImageIdentity: not null } process)
            return null;

        // A tracked wrapper may own a window of its own before the game takes over.
        if (status.Initial is { } initial && process.Pid == initial.Pid &&
            process.CreationFileTime == initial.CreationFileTime)
        {
            if (snapshot.Installation.Compatibility?.UseSteam == true || snapshot.LocaleTool is not null ||
                !Path.GetExtension(snapshot.Executable.FinalPath).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                process.ImageIdentity != snapshot.Executable.Identity ||
                !StringComparer.OrdinalIgnoreCase.Equals(process.ImagePath, snapshot.Executable.FinalPath))
                return null;
        }
        else if (!LaunchFileRules.IsContinuationExecutable(Path.GetFileName(process.ImagePath)) ||
            !PathObservation.Within(process.ImagePath, snapshot.Folder.FinalPath))
            return null;

        return process;
    }
}
