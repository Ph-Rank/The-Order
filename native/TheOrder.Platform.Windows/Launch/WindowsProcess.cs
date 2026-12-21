using System.Buffers;
using System.Text;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TheOrder.Platform.Windows;

internal static class WindowsProcess
{
    // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION. Bind all observations to one generation.
    internal static SafeProcessHandle Observe(int pid) => OpenProcess(0x101000, false, pid);

    internal static ProcessPresence Presence(int pid, long created)
    {
        using var handle = Observe(pid);
        if (handle.IsInvalid)
            return Marshal.GetLastWin32Error() == 87 ? ProcessPresence.Inactive : ProcessPresence.Unknown;
        if (!GetProcessTimes(handle, out var creation, out _, out _, out _))
            return ProcessPresence.Unknown;
        if (creation != created) return ProcessPresence.Inactive;
        return WaitForSingleObject(handle, 0) switch
        {
            0 => ProcessPresence.Inactive,
            258 => ProcessPresence.Active,
            _ => ProcessPresence.Unknown
        };
    }

    // Audio compares the loaded module path. QueryFullProcessImageName resolves directory junctions.
    internal static bool MatchesModule(Process process, long created, string? path) =>
        !process.HasExited && process.StartTime.ToFileTimeUtc() == created &&
        path is not null && string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase);

    internal static string? ImagePath(SafeProcessHandle handle)
    {
        var buffer = ArrayPool<char>.Shared.Rent(32768);
        try
        {
            uint size = (uint)buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit,
        int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetProcessTimes(SafeProcessHandle process, out long creation,
        out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        [Out] char[] name, ref uint size);

    internal static StringBuilder CommandLine(string executable, IEnumerable<string> arguments)
    {
        var command = new StringBuilder(Quote(executable));
        foreach (var argument in arguments) command.Append(' ').Append(Quote(argument));
        return command;
    }

    // Windows CRT argument encoding, never shell syntax. Tested through the real fixture argv.
    internal static string Quote(string value)
    {
        var output = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }
            output.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
            output.Append(c);
            slashes = 0;
        }
        return output.Append('\\', slashes * 2).Append('"').ToString();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Startup
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public ushort Show, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupEx
    {
        public Startup Info;
        public IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int Pid, Tid;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateProcess(string application, StringBuilder command,
        IntPtr processSecurity, IntPtr threadSecurity, [MarshalAs(UnmanagedType.Bool)] bool inherit,
        uint flags, IntPtr environment, string cwd, ref StartupEx startup, out ProcessInfo info);
}
