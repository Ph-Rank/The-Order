using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TheOrder.Platform.Windows;

// Background companions must not claim that the foreground game is starting.
internal sealed class WindowsGuideHelperProcess(SafeProcessHandle handle) : IDisposable
{
    internal static WindowsGuideHelperProcess Start(string binary, IEnumerable<string> arguments)
    {
        var command = WindowsProcess.CommandLine(binary, arguments);
        const uint ForceOffFeedback = 0x80, UseShowWindow = 1, CreateNoWindow = 0x08000000;
        // Pass the plain STARTUPINFO size: this helper has no job attributes.
        var startup = new WindowsProcess.StartupEx
        {
            Info = new() { Size = Marshal.SizeOf<WindowsProcess.Startup>(), Flags = ForceOffFeedback | UseShowWindow }
        };
        if (!WindowsProcess.CreateProcess(binary, command, IntPtr.Zero, IntPtr.Zero, false, CreateNoWindow, IntPtr.Zero,
                Path.GetDirectoryName(binary)!, ref startup, out var created))
            throw new Win32Exception();
        using var thread = new SafeFileHandle(created.Thread, true);
        return new(new SafeProcessHandle(created.Process, true));
    }

    internal bool WaitForExit(int milliseconds = Timeout.Infinite)
    {
        uint result = WindowsProcess.WaitForSingleObject(handle, milliseconds == Timeout.Infinite
            ? uint.MaxValue
            : checked((uint)milliseconds));
        if (result == uint.MaxValue) throw new Win32Exception();
        return result == 0;
    }

    internal int ExitCode => GetExitCodeProcess(handle, out uint code)
        ? unchecked((int)code)
        : throw new Win32Exception();

    internal void Kill()
    {
        if (!TerminateProcess(handle, 1) && !WaitForExit(0)) throw new Win32Exception();
    }

    public void Dispose() => handle.Dispose();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);
}
