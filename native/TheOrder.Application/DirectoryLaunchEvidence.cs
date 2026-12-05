using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace TheOrder.Application;

internal enum LaunchFileRank { Support, Ordinary, PairedGameData, MatchesTitle }

// All evidence comes from names already enumerated inside one authorized directory.
internal partial struct DirectoryLaunchEvidence
{
    private HashSet<string>? dataStems;

    public void Observe(DirectoryItem item)
    {
        var suffix = item.IsDirectory ? "_Data" : ".pck";
        if (item.Name.Length <= suffix.Length || !item.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return;
        (dataStems ??= new(StringComparer.OrdinalIgnoreCase)).Add(item.Name[..^suffix.Length]);
    }

    public readonly LaunchFileRank Rank(string path, string compactTitle)
    {
        var name = Path.GetFileName(path);
        var isExe = BoundedScanner.IsGameExecutable(name);
        if (!isExe && !BoundedScanner.IsLauncherScript(name)) return LaunchFileRank.Support;
        var stem = Path.GetFileNameWithoutExtension(name);
        var paired = isExe && dataStems?.Contains(stem) == true;
        // A directory called "Patcher" and its "Patcher.exe" repeat one generic label.
        // A matching runtime data package is separate evidence even for a generic name.
        if (!paired && stem.ToLowerInvariant() is ("config" or "settings" or "helper" or "patch" or "patcher"))
            return LaunchFileRank.Support;
        var compact = Compact(stem);
        if (compact.Length > 0 && compact.Equals(compactTitle, StringComparison.OrdinalIgnoreCase)) return LaunchFileRank.MatchesTitle;
        return paired ? LaunchFileRank.PairedGameData : LaunchFileRank.Ordinary;
    }

    public readonly ImmutableArray<string> ScanChoices(List<string> paths, string name)
    {
        if (paths.Count == 0) return [];
        var compactTitle = Compact(name);
        var ranked = new List<(string Path, LaunchFileRank Rank)>(paths.Count);
        var hasExe = false;
        foreach (var path in paths)
        {
            var rank = Rank(path, compactTitle);
            if (rank == LaunchFileRank.Support) continue;
            ranked.Add((path, rank));
            hasExe |= path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        }
        return [.. ranked.Where(x => !hasExe || x.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Rank).ThenBy(x => x.Path, StringComparer.CurrentCulture).Select(x => x.Path)];
    }

    public static string Compact(string name) => NonAlphanumeric().Replace(name, "");
    [GeneratedRegex(@"[^\p{L}\p{N}]")] private static partial Regex NonAlphanumeric();
}
