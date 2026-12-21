using System.Text.RegularExpressions;

namespace TheOrder.Application.Migrations;

public static class ImportPaths
{
    private static readonly Regex DeviceName = new(
        @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])($|\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Pure syntax only. Do not enumerate or probe another manager's game directories.
    public static string? Folder(string? value)
    {
        if (value is null || value.Length is < 3 or > 2048) return null;
        if (!char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] is not ('/' or '\\')) return null;
        if (value.AsSpan(2).IndexOfAny(":%*?\"<>|") >= 0 || value.Any(char.IsControl)) return null;

        var parts = value[3..].Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        foreach (var part in parts)
            if (part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || DeviceName.IsMatch(part))
                return null;
        return char.ToUpperInvariant(value[0]) + ":\\" + string.Join('\\', parts);
    }

    public static string Key(string path) => path.Replace('/', '\\').TrimEnd('\\').ToUpperInvariant();

    public static string? Executable(string folder, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var full = Folder(value) ?? (value.Contains(':') || value.StartsWith('\\') || value.StartsWith('/')
            ? null
            : Folder(folder + "\\" + value));
        if (full is null || !full.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
            || !full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;
        string name = full[(full.LastIndexOf('\\') + 1)..].ToLowerInvariant();
        return name is "cmd.exe" or "powershell.exe" or "pwsh.exe" or "wscript.exe" or "cscript.exe" or
            "mshta.exe" or "rundll32.exe" or "regsvr32.exe" or "msiexec.exe" ? null : full;
    }
}
