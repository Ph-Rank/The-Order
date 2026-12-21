using System.IO.Enumeration;

namespace TheOrder.Platform.Windows;

// Quotas apply to the final set. Never evict the replacement target or start
// deleting files unless enough verified candidates exist to fit the new value.
internal sealed class CacheSpace(int maximumFiles, long maximumBytes, int? scanLimit = null)
{
    private readonly record struct Entry(string Path, long Bytes, long Written);

    public async Task<bool> StoreMetadataAsync(string target, byte[] bytes, Func<string, bool> canReplace,
        Func<string, bool> canEvict, Action requireCommit, string label, Func<PersistenceStage, Task>? probe = null)
    {
        // Count all files. Foreign or unreadable envelopes and a flooded directory are preserved.
        int limit = scanLimit ?? maximumFiles;
        var files = new DirectoryInfo(Path.GetDirectoryName(target)!).EnumerateFiles().Take(limit + 1).ToArray();
        if (files.Length > limit || files.Any(f => f.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            return false;
        var prior = files.SingleOrDefault(file => file.FullName.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (prior is not null && !canReplace(target)) return false;
        var remove = Plan(files, prior, bytes.Length, maximumFiles, maximumBytes, canEvict);
        if (remove is null) return false;

        await WindowsAtomicFile.WriteVerifiedAsync(target, bytes, probe, requireCommit, () =>
        {
            if (Exists(target) && !canReplace(target)) throw new IOException(label + "身份已改变，已保留原文件。");
            foreach (var path in remove)
            {
                if (!canEvict(path)) throw new IOException(label + "维护条件已改变。");
                File.Delete(path);
            }
        }).ConfigureAwait(false);
        return true;
    }

    private static bool Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    public static IReadOnlyList<string>? Plan(FileInfo[] files, FileInfo? prior, long incoming,
        int maximumFiles, long maximumBytes, Func<string, bool> canEvict) =>
        Evictions(files.Length + (prior is null ? 1 : 0) - maximumFiles,
            files.Sum(f => f.Length) - (prior?.Length ?? 0) + incoming - maximumBytes,
            files.Where(f => f != prior).Select(f => new Entry(f.FullName, f.Length, f.LastWriteTimeUtc.Ticks)),
            canEvict);

    // Large image stores only need file lengths on the common path. Do not
    // construct a FileInfo and a full path per artwork on every download.
    public static IReadOnlyList<string>? PlanImages(string target, long incoming, int maximumFiles,
        long maximumBytes, Func<string, bool>? canEvict = null)
    {
        if (incoming > maximumBytes) return null;
        var name = Path.GetFileName(target);
        var folder = Path.GetDirectoryName(target)!;
        var suffix = Path.GetExtension(name);
        var files = new FileSystemEnumerable<(bool Replacing, Entry Item)>(folder, (ref FileSystemEntry file) =>
            (file.FileName.Equals(name, StringComparison.OrdinalIgnoreCase),
                canEvict is null
                    ? new("", file.Length, 0)
                    : new(file.FileName.ToString(), file.Length, file.LastWriteTimeUtc.UtcTicks)),
            new() { AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldIncludePredicate = (ref FileSystemEntry f) => !f.IsDirectory &&
                f.FileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
        };

        List<Entry>? candidates = canEvict is null ? null : [];
        int count = 0;
        bool replaced = false;
        foreach (var (matches, file) in files)
        {
            if (++count > maximumFiles) return null;
            if (matches)
            {
                if (replaced) return null;
                replaced = true;
                continue;
            }
            incoming += file.Bytes;
            candidates?.Add(file);
        }
        return Evictions(count + (replaced ? 0 : 1) - maximumFiles, incoming - maximumBytes, candidates,
            canEvict, folder);
    }

    private static IReadOnlyList<string>? Evictions(int excessFiles, long excessBytes,
        IEnumerable<Entry>? candidates, Func<string, bool>? canEvict, string? folder = null)
    {
        if (excessFiles <= 0 && excessBytes <= 0) return [];
        if (candidates is null || canEvict is null) return null;
        var remove = new List<string>();
        foreach (var file in candidates.OrderBy(f => f.Written))
        {
            var path = folder is null ? file.Path : Path.Combine(folder, file.Path);
            if (!canEvict(path)) continue;
            remove.Add(path);
            excessBytes -= file.Bytes;
            if (--excessFiles <= 0 && excessBytes <= 0) return remove;
        }
        return null;
    }
}
