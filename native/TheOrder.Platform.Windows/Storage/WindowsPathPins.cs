using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TheOrder.Platform.Windows;

// Pins only prevent substitution while the lease is held. Identity and policy
// checks still belong to the caller and must be repeated after acquiring pins.
internal sealed class WindowsPathPins : IDisposable
{
    private readonly List<SafeFileHandle> handles = [];

    public void Dispose()
    {
        foreach (var handle in handles) handle.Dispose();
        handles.Clear();
    }

    public static WindowsPathPins DirectoryChain(string root)
    {
        var pins = new WindowsPathPins();
        try
        {
            for (DirectoryInfo? directory = new(root); directory is not null; directory = directory.Parent)
                pins.AddDirectory(directory.FullName);
            return pins;
        }
        catch
        {
            pins.Dispose();
            throw;
        }
    }

    // For an ordinary child of an already pinned parent. The profile remains writable.
    public void AddDirectory(string path)
    {
        var handle = WindowsFilesystemIdentity.Open(path, noFollow: true, FileShare.ReadWrite, access: 0);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new IOException(UiText.Get("无法固定合成目录。"), new Win32Exception());
        }
        handles.Add(handle);
    }

    // The caller already holds the profile's parent directory. Open the child itself,
    // so its name and reparse state cannot change while profile files are accessed.
    internal static SafeFileHandle? ProfileChild(string path, bool create)
    {
        if (create) Directory.CreateDirectory(path);
        var handle = WindowsFilesystemIdentity.Open(path, noFollow: true, FileShare.Read, access: 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (!create && error is 2 or 3) return null;
            throw new IOException("无法访问资料子目录。", new Win32Exception(error));
        }
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new IOException("资料子目录无效，已有文件已保留。");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    // Scanning and local evidence also deny writes to the lexical and resolved chains.
    public void HoldInspection(PathObservation directory, PathObservation? file = null)
    {
        var pinned = new HashSet<string>(StringComparer.Ordinal);
        Pin(directory.DisplayPath);
        Pin(directory.FinalPath);
        if (file is not null)
        {
            Pin(Path.GetDirectoryName(file.DisplayPath));
            Pin(Path.GetDirectoryName(file.FinalPath));
        }

        void Pin(string? path)
        {
            for (; path is not null && pinned.Add(path); path = Path.GetDirectoryName(path))
            {
                var handle = WindowsFilesystemIdentity.Open(path, noFollow: true, FileShare.Read);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    throw new IOException(file is null
                        ? UiText.Get("目录正在变化或无法安全枚举，请稍后重试。")
                        : UiText.Get("本地线索目录正在变化。"));
                }
                handles.Add(handle);
            }
        }
    }

    public void HoldLaunch(IEnumerable<PathObservation> observations)
    {
        // Pin lexical ancestors/reparse entries as well as final targets. Deny delete on
        // directories and deny write/delete on the exe until CreateProcess returns.
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var observation in observations)
        {
            string? path = observation.StoredPath;
            while (path is not null)
            {
                if (paths.Add(path))
                {
                    bool file = !observation.IsDirectory && path == observation.StoredPath;
                    var handle = WindowsFilesystemIdentity.Open(path, noFollow: true, file
                        ? FileShare.Read
                        : FileShare.ReadWrite);
                    if (handle.IsInvalid)
                    {
                        var error = Marshal.GetLastWin32Error();
                        handle.Dispose();
                        throw new LaunchValidationException(error == 5
                            ? LaunchOutcome.AccessDenied
                            : LaunchOutcome.StaleInstallation, UiText.Get("启动路径不能固定，未执行程序。"));
                    }
                    handles.Add(handle);
                }
                path = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
            }
            var target = WindowsFilesystemIdentity.Open(observation.FinalPath, noFollow: false, observation.IsDirectory
                ? FileShare.ReadWrite
                : FileShare.Read);
            if (target.IsInvalid)
            {
                target.Dispose();
                throw new LaunchValidationException(LaunchOutcome.StaleInstallation, UiText.Get("启动目标不能固定，未执行程序。"));
            }
            handles.Add(target);
        }
    }
}
