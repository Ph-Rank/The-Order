using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TheOrder.Platform.Windows;

public sealed partial class WindowsGameProcesses(IFilesystemIdentity filesystem,
    IProcessSnapshotSource? snapshots = null,
    Func<int, IObservedProcess?>? openProcess = null, Func<PathObservation>? steamClient = null) : IGameProcessPlatform
{
    public IObservedProcess Start(LaunchSnapshot snapshot, CancellationToken cancellation,
        OpenGameGuide? openGuide = null)
    {
        var script = LaunchFileRules.IsCommandScript(snapshot.Executable.StoredPath)
            ? WindowsCommandScript.Build(LaunchExecutablePath(snapshot.Executable), snapshot.Installation.Arguments)
            : null;
        var initialImage = snapshot.LocaleTool ??
            (script is null ? snapshot.Executable : filesystem.Inspect(script.Interpreter, false).Observation
            ?? throw new LaunchValidationException(LaunchOutcome.LaunchFailed, UiText.Get("Windows 命令解释器不可用，未执行脚本。")));
        if (snapshot.Installation.Compatibility?.UseSteam == true) initialImage = SteamClient();
        using var leases = new WindowsPathPins();
        leases.HoldLaunch(new[] { snapshot.Folder, snapshot.WorkingDirectory, snapshot.Executable, initialImage,
            snapshot.SuppressLegacyScaling ? null : snapshot.ScalingTool }.OfType<PathObservation>().Distinct());
        try
        {
            filesystem.Revalidate(snapshot.Folder);
            filesystem.Revalidate(snapshot.Executable);
            filesystem.Revalidate(snapshot.WorkingDirectory);
        }
        catch (InvalidDataException)
        {
            throw new LaunchValidationException(LaunchOutcome.StaleInstallation, UiText.Get("安装在启动前发生变化，未执行程序。"));
        }
        cancellation.ThrowIfCancellationRequested();
        filesystem.Revalidate(initialImage);
        var cwd = LaunchWorkingDirectory(snapshot.WorkingDirectory);
        if (cwd.Length >= 260)
            throw new LaunchValidationException(LaunchOutcome.WorkingDirectoryInvalid,
                UiText.Get("Windows 创建进程不支持此长度的工作目录；未更换目录，也未执行程序。"));
        // Atomic scope association closes the unobserved, short-lived intermediary gap.
        // Structured arguments are encoded once for CreateProcessW, without a shell.
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            IObservedProcess observed;
            if (snapshot.Installation.Compatibility?.UseSteam == true)
                observed = StartSteam(snapshot, initialImage, startedAt, cancellation);
            else
            {
                var arguments = snapshot.LocaleTool is null
                    ? snapshot.Installation.Arguments
                    : ImmutableArray.Create(LaunchExecutablePath(snapshot.Executable))
                        .AddRange(snapshot.Installation.Arguments.Select(WindowsProcess.Quote));
                if (snapshot.Installation.Compatibility?.Administrator == true)
                    observed = StartElevated(initialImage, arguments, cwd, script, startedAt);
                else
                {
                    IGameGuideLaunchPlan? guide = null;
                    try
                    {
                        guide = openGuide?.Invoke(snapshot);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                        InvalidOperationException or
                            ArgumentException)
                    { /* A companion cannot turn game launch into a failure. */ }
                    (SafeProcessHandle Handle, int Pid, WindowsProcessLifetimeScope Scope) created;
                    try
                    {
                        created = WindowsProcessLifetimeScope.Start(LaunchExecutablePath(initialImage),
                            arguments, cwd, script,
                            snapshot.Installation.Compatibility?.HighDpi == true, guide?.Environment,
                            guide is null ? null : guide.Attach);
                    }
                    catch
                    {
                        guide?.FailedBeforeCreation();
                        throw;
                    }
                    observed = new Observed(created.Pid, created.Handle, filesystem, initialImage,
                        startedAt, created.Scope);
                }
            }
            if (snapshot.Installation.Compatibility?.UseSteam == true ||
                snapshot.Installation.Compatibility?.Administrator == true)
            {
                IGameGuideLaunchPlan? companion = null;
                try
                {
                    companion = openGuide?.Invoke(snapshot);
                    if (observed.Query().Identity is { } identity) companion?.AttachObserved(identity);
                    // The OS process already exists. An unresolved launcher identity is not a
                    // creation failure; the existing launch monitor may identify its game child later.
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { /* Creation succeeded. Keep the bounded companion session for the launch monitor's later game identity. */ }
            }
            // Scaling tools own no game session and never determine its lifetime.
            if (!snapshot.SuppressLegacyScaling && snapshot.ScalingTool is { } scaling)
            {
                string notice;
                try
                {
                    filesystem.Revalidate(scaling);
                    if (FindExisting(scaling, 8192).IsEmpty)
                        using (Process.Start(new ProcessStartInfo(LaunchExecutablePath(scaling))
                        {
                            WorkingDirectory = Path.GetDirectoryName(scaling.StoredPath)!,
                            UseShellExecute = false
                        })) { }
                    notice = "Magpie 已打开，可用其快捷键开始缩放。";
                }
                catch
                {
                    notice = "游戏已启动，Magpie 未能打开；可稍后手动启动。";
                }
                if (observed is Observed native) native.AuxiliaryNotice = notice;
            }
            return observed;
        }
        catch (Win32Exception error)
        {
            throw new LaunchValidationException(error.NativeErrorCode == 1223
                ? LaunchOutcome.Cancelled
                : error.NativeErrorCode is 5 or 740 ? LaunchOutcome.AccessDenied : LaunchOutcome.LaunchFailed,
                error.NativeErrorCode == 1223
                    ? "已取消管理员授权，未启动游戏。"
                    : error.NativeErrorCode == 740
                        ? UiText.Get("此程序需要提升权限；请在安装与启动设置中开启管理员启动。")
                        : UiText.Get("Windows 未能创建游戏进程。"));
        }
    }

    private string LaunchExecutablePath(PathObservation executable)
    {
        // Ordinary Win32 spelling preserves per-application compatibility/graphics profiles
        // and argv[0] conventions. Keep the extended physical path for identity and pinning.
        var normal = ScanDirectoryPolicy.DosPath(executable.FinalPath);
        if (normal.Length >= 260 || !Path.IsPathFullyQualified(normal)) return executable.FinalPath;
        var actual = filesystem.Inspect(normal, false);
        // Prefix removal can change Win32 parsing (e.g. trailing dots/spaces). Never select
        // a different file; paths requiring extended syntax retain that syntax.
        return actual.IsValid && actual.Observation is { IsDirectory: false } observation
            && observation.Identity == executable.Identity
            && string.Equals(observation.FinalPath, executable.FinalPath, StringComparison.OrdinalIgnoreCase)
            ? normal : executable.FinalPath;
    }

    private string LaunchWorkingDirectory(PathObservation working)
    {
        var normal = ScanDirectoryPolicy.DosPath(working.FinalPath);
        var actual = filesystem.Inspect(normal);
        if (normal.Length >= 260 || !actual.IsValid || actual.Observation is not { IsDirectory: true } observed
            || observed.Identity != working.Identity ||
            !string.Equals(observed.FinalPath, working.FinalPath, StringComparison.OrdinalIgnoreCase))
            throw new LaunchValidationException(LaunchOutcome.WorkingDirectoryInvalid,
                UiText.Get("工作目录无法转换为同一身份的 Windows 启动路径，未更换目录，也未执行程序。"));
        return normal;
    }

    public ProcessPresence RevalidateExternal(ProcessIdentity identity) =>
        WindowsProcess.Presence(identity.Pid, identity.CreationFileTime);

    public IObservedProcess? Attach(ProcessIdentity identity)
    {
        var handle = WindowsProcess.Observe(identity.Pid);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        var observed = new Observed(identity.Pid, handle, filesystem);
        if (observed.Query().Identity != identity)
        {
            observed.Dispose();
            return null;
        }
        return observed;
    }

    public ImmutableArray<ProcessIdentity> FindExisting(PathObservation executable, int maximumProcesses)
    {
        var rows = Capture(maximumProcesses);
        if (rows is null)
            throw new LaunchValidationException(LaunchOutcome.LaunchFailed, UiText.Get("无法完成启动前进程检查，未重复创建程序。"));
        var result = ImmutableArray.CreateBuilder<ProcessIdentity>();
        foreach (var row in rows.Rows.Where(r =>
            string.Equals(r.Name, Path.GetFileName(executable.StoredPath), StringComparison.OrdinalIgnoreCase)))
        {
            using var observed = Open(row.Pid);
            var value = observed?.Query();
            if (value?.State == ProcessTrackingState.Exited) continue;
            if (value?.Identity?.ImageIdentity is null)
                throw new LaunchValidationException(LaunchOutcome.AccessDenied,
                    UiText.Get("存在同名但无法查询的进程，请先确认游戏是否已运行。"));
            if (value.Identity.ImageIdentity == executable.Identity) result.Add(value.Identity);
        }
        return result.ToImmutable();
    }

    public ProcessTreeObservation Descendants(ImmutableArray<ProcessObservation> ancestors,
        int maximumProcesses, int maximumCandidates, IProcessLifetimeScope? launchScope = null)
    {
        var snapshot = Capture(maximumProcesses);
        return snapshot is null
            ? new([], false)
            : ProcessSnapshotGeneration.Bind(snapshot, ancestors, maximumCandidates, Open, launchScope);
    }

    private IObservedProcess? Open(int pid)
    {
        if (openProcess is not null) return openProcess(pid);
        var handle = WindowsProcess.Observe(pid);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        return new Observed(pid, handle, filesystem);
    }

    private ProcessSnapshot? Capture(int maximum) => snapshots is null ? Snapshot(maximum) : snapshots.Capture(maximum);

    private static ProcessSnapshot? Snapshot(int maximum)
    {
        var before = DateTimeOffset.UtcNow.ToFileTime();
        using var handle = CreateToolhelp32Snapshot(2, 0);
        if (handle.IsInvalid) return null;
        var item = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32First(handle, ref item))
            return Marshal.GetLastWin32Error() == 18 ? new(before, []) : null;
        var rows = ImmutableArray.CreateBuilder<ProcessSnapshotRow>();
        do
        {
            if (rows.Count >= maximum) return null;
            rows.Add(new((int)item.Pid, (int)item.Parent, item.Name));
        } while (Process32Next(handle, ref item));
        return Marshal.GetLastWin32Error() == 18 ? new(before, rows.ToImmutable()) : null;
    }

    private sealed class Observed : IObservedProcess
    {
        private readonly SafeProcessHandle handle;
        private readonly WindowsProcessLifetimeScope? scope;
        private readonly IFilesystemIdentity filesystem;
        private readonly PathObservation? expected;
        private ProcessIdentity? identity;

        public int Pid { get; }
        public long? StartTimestamp { get; }
        public string? AuxiliaryNotice { get; set; }

        public Observed(int pid, SafeProcessHandle handle, IFilesystemIdentity filesystem,
            PathObservation? expected = null, long? startedAt = null, WindowsProcessLifetimeScope? scope = null)
        {
            Pid = pid;
            this.handle = handle;
            this.filesystem = filesystem;
            this.expected = expected;
            StartTimestamp = startedAt;
            this.scope = scope;
        }

        public IProcessLifetimeScope? RetainLifetimeScope() => scope?.Retain();

        public ProcessObservation Query()
        {
            try
            {
                var retained = handle;
                uint wait = WindowsProcess.WaitForSingleObject(retained, 0);
                if (wait is not (0 or 258) ||
                    !WindowsProcess.GetProcessTimes(retained, out var creation, out var exit, out _, out _))
                    return new(identity, ProcessTrackingState.Unknown);
                if (identity is null)
                {
                    PathObservation? image = expected;
                    if (WindowsProcess.ImagePath(retained) is { } name)
                        image = filesystem.Inspect(name, false).Observation ?? expected;
                    if (image is not null) identity = new(Pid, creation, image.FinalPath, image.Identity);
                }
                int? parent = NtQueryInformationProcess(retained, 0, out var basic,
                    (uint)Marshal.SizeOf<BasicProcessInformation>(), out _) >= 0
                    ? checked((int)basic.ParentPid) : null;
                if (wait == 0)
                    return new(identity, ProcessTrackingState.Exited, exit > 0 ? exit : null, ParentPid: parent);
                bool window = false;
                // A window is supplementary handoff evidence. Failure/racing exit in this
                // optional query must not discard the retained handle's lifetime evidence.
                try
                {
                    using var live = Process.GetProcessById(Pid);
                    window = live.MainWindowHandle != IntPtr.Zero;
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException) { }
                return new(identity, identity is null
                    ? ProcessTrackingState.RunningLimited
                    : ProcessTrackingState.RunningConfirmed, HasWindow: window, ParentPid: parent);
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or
                ArgumentException or IOException or UnauthorizedAccessException)
            {
                return new(identity, ProcessTrackingState.Unknown);
            }
        }

        public void Dispose()
        {
            handle.Dispose();
            scope?.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Pid;
        public nuint Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicProcessInformation
    {
        public nint ExitStatus, PebAddress, AffinityMask, BasePriority;
        public nuint Pid, ParentPid;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int kind,
        out BasicProcessInformation info, uint size, out uint returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
}
