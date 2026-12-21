using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TheOrder.Platform.Windows;

// Shared Phase 2 atomic replacement primitive; callers retain transaction and ownership policy.
internal static class WindowsAtomicFile
{
    internal static Task WriteVerifiedAsync(string target, byte[] bytes, Func<PersistenceStage, Task>? probe,
        Action requireCommit, Action recheck)
    {
        requireCommit();
        return WriteAsync(target, bytes, async stage =>
        {
            if (probe is not null) await probe(stage).ConfigureAwait(false);
            if (stage is PersistenceStage.BeforeTempWrite or PersistenceStage.BeforeReplace)
                requireCommit();
            // After entering replacement the persisted value must not be reported as rolled back.
            if (stage == PersistenceStage.BeforeReplace) recheck();
        });
    }

    public static async Task<PersistenceReceipt> WriteAsync(string target, ReadOnlyMemory<byte> bytes,
        Func<PersistenceStage, Task>? probe = null,
        CancellationToken cancellation = default)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool committed = false;
        try
        {
            CheckExisting(target);
            cancellation.ThrowIfCancellationRequested();
            await Reach(probe, PersistenceStage.BeforeTempWrite).ConfigureAwait(false);
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var split = bytes.Length / 2;
                await file.WriteAsync(bytes[..split]).ConfigureAwait(false);
                await Reach(probe, PersistenceStage.DuringTempWrite).ConfigureAwait(false);
                await file.WriteAsync(bytes[split..]).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            await Reach(probe, PersistenceStage.AfterTempWrite).ConfigureAwait(false);
            await Reach(probe, PersistenceStage.BeforeReplace).ConfigureAwait(false);
            CheckExisting(target);
            cancellation.ThrowIfCancellationRequested();
            await Reach(probe, PersistenceStage.Replace).ConfigureAwait(false);
            // Same-directory MoveFileEx REPLACE_EXISTING | WRITE_THROUGH, one atomic namespace switch.
            // No target is ever truncated or deleted first. The backup is the canonical lastGood.
            // FileStream handles extended paths, but this Win32 call otherwise depends
            // on the host manifest. A short target plus our GUID suffix can exceed
            // MAX_PATH even when the Profile itself is ordinary. Keep the same paths,
            // same-directory atomic switch and WRITE_THROUGH durability in every host.
            var extended = temp.Length >= 260 || target.Length >= 260;
            if (!MoveFileEx(extended ? ExtendedPath(temp) : temp, extended ? ExtendedPath(target) : target, 0x1 | 0x8))
                throw new IOException(UiText.Get("原子替换失败。"), new Win32Exception());
            committed = true;
            await Reach(probe, PersistenceStage.AfterReplace).ConfigureAwait(false);
            return new();
        }
        catch (Exception) when (committed)
        {
            // The primary namespace switch has already succeeded. Never report it as rolled back.
            // Backup-only warnings are safe to continue: its new contents equal lastGood.
            return new(UiText.Get("替换已完成；提交后检查发生 I/O 错误。"));
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static Task Reach(Func<PersistenceStage, Task>? probe, PersistenceStage stage) => probe?.Invoke(stage) ??
        Task.CompletedTask;

    private static string ExtendedPath(string path)
    {
        path = Path.GetFullPath(path);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    internal static void CheckExisting(string path)
    {
        try
        {
            using var file = WindowsFilesystemIdentity.OpenChecked(path);
        }
        catch (FileNotFoundException) { }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string target, uint flags);
}
