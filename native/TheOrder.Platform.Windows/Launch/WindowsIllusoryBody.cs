using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace TheOrder.Platform.Windows;

public enum IllusoryBodyAvailability { Missing, UpdateRequired, Ready, Unsupported, UpgradeAvailable }

public enum IllusoryBodyResult
{
    Presented,
    GameUnavailable,
    WindowUnavailable,
    PlayerUnavailable,
    Busy,
    CaptureDenied,
    FileEnvironmentChanged,
    TimedOut
}

public sealed partial class WindowsIllusoryBody(IIllusoryBodyFeed feed,
    IPreferenceStore<IllusoryBodyPreference> preferences, string profileDirectory)
{
    private const string HandoffProperty = "IllusoryBody.TheOrder.v3.";
    private const uint WaitTimeout = 0x102;
    private static readonly JsonSerializerOptions HandoffJson = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan StartupWindowDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan WindowSettleTime = TimeSpan.FromMilliseconds(550);
    private readonly SemaphoreSlim operation = new(1, 1);

    private readonly record struct GameWindow(nint Handle, int Width, int Height);

    public async Task<IllusoryBodyResult> StartAsync(nint owner, LaunchStatus started, Func<LaunchStatus> status,
        IllusoryBodyPreference options, bool dark, CancellationToken cancellation)
    {
        if (!options.IsValid() || !options.Enabled) return IllusoryBodyResult.PlayerUnavailable;
        using var launch = SemaphoreLease.TryEnter(operation, cancellation);
        if (launch is null) return IllusoryBodyResult.Busy;
        try
        {
            return await Task.Run(() => StartCoreAsync(owner, started, status, options, dark, cancellation),
                cancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (IsInstallationError(error))
        {
            return IllusoryBodyResult.PlayerUnavailable;
        }
    }

    private async Task<IllusoryBodyResult> StartCoreAsync(nint owner, LaunchStatus started, Func<LaunchStatus> status,
        IllusoryBodyPreference options, bool dark, CancellationToken cancellation)
    {
        if (!started.ProcessCreated || started.Snapshot is not { SuppressLegacyScaling: true } snapshot ||
            GetWindowThreadProcessId(owner, out var ownerPid) == 0 || ownerPid != Environment.ProcessId)
            return IllusoryBodyResult.GameUnavailable;

        if (FindInstallation().Player is not { } installed)
            return IllusoryBodyResult.PlayerUnavailable;
        var runtimePath = installed.Runtime;
        using var runtime = WindowsPathPins.DirectoryChain(runtimePath);
        VerifyRegisteredRuntime(runtimePath, installed.Manifest, cancellation);

        var watch = Stopwatch.StartNew();
        GameTarget? candidate = null;
        TimeSpan stableSince = default;
        var focusRequested = false;
        while (watch.Elapsed < TimeSpan.FromSeconds(25))
        {
            cancellation.ThrowIfCancellationRequested();
            var current = status();
            if (current.Snapshot?.OperationId != snapshot.OperationId || current.Tracking is
                ProcessTrackingState.Exited or ProcessTrackingState.Detached or ProcessTrackingState.RunningLimited)
                return IllusoryBodyResult.GameUnavailable;

            var foreground = GetForegroundWindow();
            var target = FindTarget(current, snapshot.OperationId, owner, foreground);
            if (candidate != target)
            {
                // A size change, new child process or loss of focus restarts the stability test.
                candidate = target;
                stableSince = watch.Elapsed;
                focusRequested = false;
            }
            else if (target is { } stable && watch.Elapsed - stableSince >= WindowSettleTime)
            {
                if (foreground == stable.Window.Handle)
                    return await HandOffAsync(stable, owner, installed, status, options, dark, cancellation)
                        .ConfigureAwait(false);

                // Activation can complete on the game's thread after this call returns.
                if (foreground == owner && !focusRequested)
                {
                    focusRequested = true;
                    SetForegroundWindow(stable.Window.Handle);
                }
            }
            await Task.Delay(150, cancellation).ConfigureAwait(false);
        }
        return IllusoryBodyResult.WindowUnavailable;
    }

    private readonly record struct GameTarget(Guid OperationId, ProcessIdentity Process, GameWindow Window);

    private static GameTarget? FindTarget(LaunchStatus current, Guid operationId, nint owner, nint foreground)
    {
        // The five seconds belong to the actual game, including after a launcher handoff.
        if (UpscaledLaunchTarget.Confirmed(current, operationId) is not { } process ||
            DateTime.UtcNow.ToFileTimeUtc() - process.CreationFileTime < StartupWindowDelay.Ticks ||
            UniqueGameWindow(process.Pid) is not { } window)
            return null;
        if (foreground != window.Handle && foreground != owner && foreground != 0) return null;
        return new(operationId, process, window);
    }

    // Retain the game handle and the caller's request property until the player
    // replies. A new process with the same PID or HWND cannot inherit the launch.
    private static async Task<IllusoryBodyResult> HandOffAsync(GameTarget verified, nint owner,
        Installation installed, Func<LaunchStatus> status, IllusoryBodyPreference options, bool dark,
        CancellationToken cancellation)
    {
        ProcessIdentity? CurrentGame() => UpscaledLaunchTarget.Confirmed(status(), verified.OperationId);
        if (CurrentGame() != verified.Process) return IllusoryBodyResult.GameUnavailable;

        using var game = WindowsProcess.Observe(verified.Process.Pid);
        using var caller = Process.GetCurrentProcess();
        bool SameGame() => !game.IsInvalid && WindowsProcess.WaitForSingleObject(game, 0) == WaitTimeout &&
            GetWindowThreadProcessId(verified.Window.Handle, out var pid) != 0 && pid == verified.Process.Pid &&
            CurrentGame() == verified.Process;

        if (game.IsInvalid || !WindowsProcess.GetProcessTimes(game, out var created, out _, out _, out _) ||
            created != verified.Process.CreationFileTime || !SameGame() ||
            UniqueGameWindow(verified.Process.Pid) != verified.Window)
            return IllusoryBodyResult.GameUnavailable;
        if (GetForegroundWindow() != verified.Window.Handle || !SameGame())
            return IllusoryBodyResult.WindowUnavailable;
        if (!WindowsProcess.GetProcessTimes(caller.SafeHandle, out var callerCreated, out _, out _, out _) ||
            FindMatchingPackage(installed.Build) is null)
            return IllusoryBodyResult.PlayerUnavailable;

        cancellation.ThrowIfCancellationRequested();
        var id = Guid.NewGuid().ToString("N");
        var property = HandoffProperty + id;
        if (!SetPropW(owner, property, 2)) return IllusoryBodyResult.PlayerUnavailable;
        try
        {
            var settings = EncodeSettings(options, dark);
            var target = verified.Window.Handle;
            var expiry = Environment.TickCount64 + 60_000;
            var request = FormattableString.Invariant(
                $"--the-order {id} {(nuint)owner} {Environment.ProcessId} {callerCreated} {(nuint)target} {verified.Process.Pid} {created} {expiry} {settings}");
            if (!ActivatePlayer(request)) return IllusoryBodyResult.PlayerUnavailable;
            return await AwaitReplyAsync(property, installed.Runtime, SameGame, cancellation).ConfigureAwait(false);
        }
        finally
        {
            RemovePropW(owner, property);
        }
    }

    private static string EncodeSettings(IllusoryBodyPreference options, bool dark) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
        {
            effect = (int)options.Effect,
            display = (int)options.Display,
            gpu = (int)options.Gpu,
            rate = options.FrameLimit,
            device = options.GpuDevice is { } card ? new[] { card.Index, card.Vendor, card.Device } : null,
            partial = options.SavePowerOnStillImages,
            language = UiText.Language,
            dark
        }, HandoffJson));

    private static async Task<IllusoryBodyResult> AwaitReplyAsync(string property, string runtimePath,
        Func<bool> sameGame, CancellationToken cancellation)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!sameGame()) return IllusoryBodyResult.GameUnavailable;
            switch (ReadPlayerReply(property, runtimePath))
            {
                case 2: return IllusoryBodyResult.Presented;
                case 4: return IllusoryBodyResult.GameUnavailable;
                case 5: return IllusoryBodyResult.CaptureDenied;
                case 6: return IllusoryBodyResult.PlayerUnavailable;
                case 7: return IllusoryBodyResult.Busy;
                case 8: return IllusoryBodyResult.FileEnvironmentChanged;
            }
            await Task.Delay(160, cancellation).ConfigureAwait(false);
        }
        return IllusoryBodyResult.TimedOut;
    }

    private static int ReadPlayerReply(string property, string runtimePath)
    {
        int reply = 0;
        var expected = Path.Combine(runtimePath, "ui", "VnUpscaler.WinUI.exe");
        EnumWindows((window, _) =>
        {
            var value = (int)GetPropW(window, property);
            if (value is < 1 or > 8 || GetWindowThreadProcessId(window, out var pid) == 0) return true;
            using var process = WindowsProcess.Observe((int)pid);
            if (process.IsInvalid || WindowsProcess.WaitForSingleObject(process, 0) != WaitTimeout)
                return true;
            if (!string.Equals(WindowsProcess.ImagePath(process), expected, StringComparison.OrdinalIgnoreCase))
                return true;
            reply = value;
            return false;
        }, 0);
        return reply;
    }

    private static bool ActivatePlayer(string arguments)
    {
        object? manager = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!;
            manager = Activator.CreateInstance(type);
            return manager is IApplicationActivationManager activation &&
                activation.ActivateApplication(IllusoryBodyRelease.PackageFamily + "!Player", arguments,
                    0, out var pid) >= 0 && pid != 0;
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or
            InvalidCastException or Win32Exception)
        {
            return false;
        }
        finally
        {
            if (manager is not null && Marshal.IsComObject(manager)) Marshal.ReleaseComObject(manager);
        }
    }

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string id,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments,
            uint options, out uint process);
    }

    private static GameWindow? UniqueGameWindow(int process)
    {
        GameWindow? found = null;
        EnumWindows((window, _) =>
        {
            if (GetWindowThreadProcessId(window, out var pid) == 0 || pid != process ||
                !IsWindowVisible(window) || IsIconic(window) || GetWindow(window, 4) != 0 ||
                ((long)GetWindowLongPtrW(window, -20) & 0x08000080) != 0 ||
                !GetClientRect(window, out var size) || size.Right < 100 || size.Bottom < 100 ||
                DwmGetWindowAttribute(window, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
            if (found is not null)
            {
                found = null;
                return false;
            }
            found = new(window, size.Right, size.Bottom);
            return true;
        }, 0);
        return found;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetPropW(nint window, string key, nint value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetPropW(nint window, string key);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint RemovePropW(nint window, string key);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint state);

    private delegate bool EnumWindowsProc(nint window, nint state);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint window, int index);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out Rect rectangle);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out int result, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }
}
