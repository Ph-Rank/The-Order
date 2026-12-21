using System.Text;

namespace TheOrder.Application;

// Read the selected library's appmanifest_<id>.acf only. A Steam app ID
// identifies an installation source, never a confirmed catalog binding.
public static class SteamManifest
{
    public const int MaxLength = 1_048_576;

    public static (string Id, string Folder, string Name) Parse(string file, string source)
    {
        if (source.Length > MaxLength || source.Contains('\0'))
            throw new InvalidDataException("Steam 清单过大或无效。");

        var state = new Reader(source).ReadAppState();
        var id = state.GetValueOrDefault("appid");
        var name = state.GetValueOrDefault("name");
        var folder = state.GetValueOrDefault("installdir");
        const uint fullyInstalled = 4;
        if (!CatalogIds.IsStoredNumber(id) || Path.GetFileName(file) != $"appmanifest_{id}.acf"
            || string.IsNullOrWhiteSpace(name) || name.Length > 2000
            || string.IsNullOrWhiteSpace(folder) || folder is "." or ".." || folder.IndexOfAny(['\\', '/', ':']) >= 0
            || !uint.TryParse(state.GetValueOrDefault("StateFlags"), out var flags) || (flags & fullyInstalled) == 0)
            throw new InvalidDataException("尚未安装完成或清单无效。");
        return (id, folder, name);
    }

    // Validate every KeyValues block (including duplicate keys), but keep
    // only direct fields of the top-level AppState. Nested depots are unrelated.
    private sealed class Reader(string source)
    {
        private int offset;
        private int tokenCount;
        private readonly Dictionary<string, string> fields = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> ReadAppState()
        {
            var root = ReadBlock(0);
            if (!root.Contains("AppState")) throw new InvalidDataException("清单缺少 AppState。");
            return fields;
        }

        private HashSet<string> ReadBlock(int depth, bool inAppState = false)
        {
            if (depth > 16) throw new InvalidDataException("Steam 清单嵌套过深。");
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (Token() is { } key)
            {
                if (key == "}")
                {
                    if (depth == 0) throw new InvalidDataException("Steam 清单无效。");
                    return keys;
                }
                if (key == "{") throw new InvalidDataException("Steam 清单键无效。");
                var value = Token() ?? throw new InvalidDataException("Steam 清单缺少值。");
                if (value == "}") throw new InvalidDataException("Steam 清单缺少值。");

                if (value == "{")
                    ReadBlock(depth + 1, depth == 0 && key.Equals("AppState", StringComparison.OrdinalIgnoreCase));
                if (!keys.Add(key)) throw new InvalidDataException("Steam 清单含重复字段。");
                if (inAppState && value != "{") fields[key] = value;
            }
            if (depth > 0) throw new InvalidDataException("Steam 清单不完整。");
            return keys;
        }

        private string? Token()
        {
            if (++tokenCount > 50000) throw new InvalidDataException("Steam 清单项目过多。");
            while (offset < source.Length)
            {
                if (char.IsWhiteSpace(source[offset])) offset++;
                else if (source.AsSpan(offset).StartsWith("//"))
                {
                    while (offset < source.Length && source[offset] != '\n') offset++;
                }
                else break;
            }
            if (offset == source.Length) return null;
            int start = offset;
            char first = source[offset++];
            if (first is '{' or '}') return first.ToString();
            if (first == '"') return Quoted();
            while (offset < source.Length && !char.IsWhiteSpace(source[offset]) && source[offset] is not ('{' or '}'))
                offset++;
            return source[start..offset];
        }

        private string Quoted()
        {
            StringBuilder? escaped = null;
            int start = offset;
            while (offset < source.Length)
            {
                char c = source[offset++];
                if (c == '"') return escaped?.ToString() ?? source[start..(offset - 1)];
                if (c == '\\' && offset < source.Length && source[offset] is '"' or '\\')
                {
                    escaped ??= new StringBuilder().Append(source, start, offset - start - 1);
                    c = source[offset++];
                }
                escaped?.Append(c);
                if ((escaped?.Length ?? offset - start) > 32768)
                    throw new InvalidDataException("Steam 清单字段过长。");
            }
            throw new InvalidDataException("Steam 清单字符串不完整。");
        }
    }
}
