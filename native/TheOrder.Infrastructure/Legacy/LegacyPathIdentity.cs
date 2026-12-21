namespace TheOrder.Infrastructure.Legacy;

// Lexical Windows identity for legacy library records, never a file-access authorization.
// Mirrors library.ts absolutePath (trim/isAbsolute/normalize) + pathKey (resolve/lowercase).
// Unlike filesystem canonicalization, Node preserves trailing dots/spaces in path segments.
public static class LegacyPathIdentity
{
    public static string Create(string storedPath, string? currentDirectory = null)
    {
        var (device, parts, _) = Split(storedPath);
        if (device.Length == 0)
        {
            var context = (currentDirectory ?? Environment.CurrentDirectory).Replace('/', '\\');
            (device, _, _) = Root(context);
            if (device.Length == 0) throw new InvalidDataException("无法解析旧版安装路径的当前驱动器。");
        }
        return LegacyPathCase.Lower(device + "\\" + string.Join('\\', parts));
    }

    public static bool Contains(string rootKey, string targetKey) => targetKey == rootKey ||
        targetKey.StartsWith(rootKey.TrimEnd('\\') + "\\", StringComparison.Ordinal);

    // path.win32.normalize retains case, root-relative paths and a trailing separator.
    public static string Normalize(string storedPath)
    {
        var (device, parts, trailing) = Split(storedPath);
        return device + "\\" + string.Join('\\', parts) + (parts.Count > 0 && trailing ? "\\" : "");
    }

    private static (string Device, List<string> Parts, bool Trailing) Split(string storedPath)
    {
        var path = LibraryText.Trim(storedPath).Replace('/', '\\');
        var (device, start, absolute) = Root(path);
        if (!absolute) throw new InvalidDataException("旧版安装路径必须为绝对路径。");
        var parts = new List<string>();
        foreach (var part in path[start..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            }
            else if (part != ".") parts.Add(part);
        return (device, parts, path.EndsWith('\\'));
    }

    private static (string Device, int Start, bool Absolute) Root(string path)
    {
        if (path.Length == 0) return ("", 0, false);
        if (path[0] == '\\')
        {
            // Exactly two leading separators can introduce a UNC server/share.
            if (path.Length > 2 && path[1] == '\\' && path[2] != '\\')
            {
                var serverEnd = path.IndexOf('\\', 2);
                if (serverEnd > 2)
                {
                    var shareStart = serverEnd;
                    while (shareStart < path.Length && path[shareStart] == '\\') shareStart++;
                    var shareEnd = path.IndexOf('\\', shareStart);
                    if (shareEnd < 0) shareEnd = path.Length;
                    if (shareEnd > shareStart)
                        return (path[..serverEnd] + "\\" + path[shareStart..shareEnd], shareEnd, true);
                }
            }
            return ("", 1, true);
        }
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
            return (path[..2], 3, true);
        return ("", 0, false);
    }
}
