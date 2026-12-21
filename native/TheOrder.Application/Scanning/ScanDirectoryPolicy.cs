using System.Text.RegularExpressions;

namespace TheOrder.Application;

public static partial class ScanDirectoryPolicy
{
    private static readonly ImmutableHashSet<string> SkippedDirectories = ImmutableHashSet
        .Create(StringComparer.OrdinalIgnoreCase,
        "node_modules", ".git", ".svn", ".potatovn", "$recycle.bin", "system volume information",
        "windows", "redist", "_commonredist", "汉化补丁", "补丁", "patches", "_patch", "backup", "beifen");

    // These names are excluded only at a volume boundary, not in arbitrary game subfolders.
    internal static readonly ImmutableHashSet<string> VolumeDirectories = ImmutableHashSet
        .Create(StringComparer.OrdinalIgnoreCase,
        "Program Files", "Program Files (x86)", "ProgramData", "Recovery", "Windows.old", "Boot", "EFI", "Config.Msi",
        "$Windows.~BT", "$Windows.~WS", "$Extend", "$Recycle.Bin", "System Volume Information", "Windows");

    public static string DosPath(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..]
        : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    public static bool IsLocalDriveRoot(string path)
    {
        var value = DosPath(path).Replace('/', '\\');
        return value.Length == 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '\\';
    }

    public static bool IsDriveRoot(PathObservation path) => IsLocalDriveRoot(path.DisplayPath) ||
        IsLocalDriveRoot(path.FinalPath);

    internal static bool IsPatchOrBackup(PathObservation root) => PatchDirectory().IsMatch(root.FinalPath);

    public static bool SkipChild(PathObservation parent, string name) =>
        SkippedDirectories.Contains(name)
        || IsDriveRoot(parent) && VolumeDirectories.Contains(name);

    public static string CandidateName(PathObservation folder)
    {
        // A mount-point alias may resolve to a volume root. Keep its folder name; never
        // turn the entire local alias path into a title that could become a metadata query.
        var name = Path.GetFileName(folder.DisplayPath);
        return name.Length > 0 ? name : UiText.Format($"磁盘 {ScanDirectoryPolicy.DosPath(folder.DisplayPath)} 中的游戏");
    }

    internal static string CandidateName(PathObservation folder, PathObservation root)
    {
        var name = CandidateName(folder);
        if (name.ToLowerInvariant() is not ("win32" or "win64" or "x86" or "x64")) return name;
        // Only borrow a title across a complete, observed packaging path inside the selection.
        // Keep the actual executable folder for import validation and duplicate detection.
        var relative = Path.GetRelativePath(root.DisplayPath, folder.DisplayPath);
        if (Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar,
            StringComparison.Ordinal))
            return name;
        var binaryFolder = Path.GetDirectoryName(relative);
        if (string.IsNullOrEmpty(binaryFolder) ||
            Path.GetFileName(binaryFolder).ToLowerInvariant() is not ("bin" or "binaries"))
            return name;
        var installPath = Path.GetDirectoryName(Path.GetDirectoryName(folder.DisplayPath));
        return Path.GetFileName(installPath) is { Length: > 0 } title ? title : name;
    }

    [GeneratedRegex(@"(?:^|[\\/])(?:汉化补丁|补丁|patches|_patch|backup|beifen)(?:[\\/]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PatchDirectory();
}
