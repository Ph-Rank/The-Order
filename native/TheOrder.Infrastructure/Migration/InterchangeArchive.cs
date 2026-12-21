using System.IO.Compression;
using TheOrder.Application.Migrations;
using System.Text;
using System.Text.RegularExpressions;

namespace TheOrder.Infrastructure.Migration;

// No archive path is ever used as an output path. Database members are copied to
// randomly named, exclusively owned temporary files; SQL from an input is never run.
internal sealed class InterchangeArchive : IDisposable
{
    private readonly ZipArchive zip;

    internal Dictionary<string, ZipArchiveEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal const int MaximumJsonBytes = 32 * 1024 * 1024;

    internal InterchangeArchive(Stream source, CancellationToken cancellation, bool portableNames = true)
    {
        if (!source.CanSeek || source.Length > ImportValidation.MaximumArchiveBytes)
            throw new InvalidDataException("SOURCE_TOO_LARGE");
        CheckDirectory(source);
        source.Position = 0;
        zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        try
        {
            long expanded = 0;
            foreach (var entry in zip.Entries)
            {
                cancellation.ThrowIfCancellationRequested();
                IndexEntry(entry, ref expanded, portableNames);
            }
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    // The standalone PotatoVN reader historically accepts trailing dots/spaces in
    // unrelated names. Import through the multi-manager entry requires portable paths.
    private void IndexEntry(ZipArchiveEntry entry, ref long expanded, bool portableNames)
    {
        var name = entry.FullName.Replace('\\', '/');
        if (name.Length > 1000 || name.Any(char.IsControl) || name.StartsWith('/') || name.Contains(':')
            || portableNames && name.Length == 0
            || name.Split('/').Any(part => part is "." or ".." ||
                portableNames && (part.EndsWith('.') || part.EndsWith(' ')))
            || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 || !Entries.TryAdd(name, entry))
            throw new InvalidDataException("UNSAFE_OR_DUPLICATE_ARCHIVE_PATH");
        expanded = checked(expanded + entry.Length);
        if (expanded > 2L * 1024 * 1024 * 1024 || entry.Length > 1024L * 1024 * 1024)
            throw new InvalidDataException("ARCHIVE_EXPANSION_LIMIT");
    }

    private static void CheckDirectory(Stream source)
    {
        var size = (int)Math.Min(source.Length, 65557);
        source.Position = source.Length - size;
        var tail = new byte[size];
        source.ReadExactly(tail);
        for (var i = size - 22; i >= 0; i--)
        {
            if (BitConverter.ToUInt32(tail, i) != 0x06054b50) continue;
            if (i + 22 + BitConverter.ToUInt16(tail, i + 20) != size) continue;
            var count = BitConverter.ToUInt16(tail, i + 10);
            if (BitConverter.ToUInt32(tail, i + 4) != 0 || count > 30000 || count == 65535 ||
                count != BitConverter.ToUInt16(tail, i + 8)
                || BitConverter.ToUInt32(tail, i + 12) > 12 * 1024 * 1024
                || (long)BitConverter.ToUInt32(tail, i + 16) + BitConverter
                    .ToUInt32(tail, i + 12) > source.Length - size + i)
                throw new InvalidDataException("ARCHIVE_DIRECTORY_LIMIT_OR_ZIP64_UNSUPPORTED");
            return;
        }
        throw new InvalidDataException("ARCHIVE_DIRECTORY_INVALID");
    }

    internal bool Has(string name) => Entries.ContainsKey(name);

    internal long CopyMember(string name, Stream output, int maximum, CancellationToken cancellation)
    {
        var entry = Entries.GetValueOrDefault(name) ?? throw new InvalidDataException("MISSING_BACKUP_MEMBER");
        if (entry.Length > maximum || entry.Length > 1024 * Math.Max(entry.CompressedLength, 1))
            throw new InvalidDataException("METADATA_EXPANSION_LIMIT");
        using var input = entry.Open();
        var buffer = new byte[65536];
        long written = 0;
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            written += count;
            if (written > maximum) throw new InvalidDataException("METADATA_EXPANSION_LIMIT");
            if (written > entry.Length) throw new InvalidDataException("TRUNCATED_BACKUP_MEMBER");
            output.Write(buffer, 0, count);
        }
        if (written != entry.Length) throw new InvalidDataException("TRUNCATED_BACKUP_MEMBER");
        return written;
    }

    internal ReadOnlyMemory<byte> Read(string name, CancellationToken cancellation)
    {
        using var buffer = new MemoryStream();
        CopyMember(name, buffer, MaximumJsonBytes, cancellation);
        return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
    }

    internal string Text(string name, CancellationToken cancellation) =>
        new UTF8Encoding(false, true).GetString(Read(name, cancellation).Span).TrimStart('\ufeff');

    public void Dispose() => zip.Dispose();
}

internal sealed class InterchangeTemp : IDisposable
{
    private readonly string parent = Path.GetFullPath(Path.GetTempPath());

    internal string Root { get; }

    internal InterchangeTemp()
    {
        Root = Path.Combine(parent, "the-order-interchange-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(Root)) throw new IOException("TEMP_COLLISION");
        Directory.CreateDirectory(Root);
    }

    internal string Extract(InterchangeArchive archive, string member, string safeName, CancellationToken token)
    {
        if (!Regex.IsMatch(safeName, "^[a-z0-9.-]{1,60}$", RegexOptions.CultureInvariant))
            throw new InvalidDataException();
        var path = Path.Combine(Root, safeName);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        archive.CopyMember(member, output, 64 * 1024 * 1024, token);
        return path;
    }

    public void Dispose()
    {
        // Only our new UUID child can be removed. Never follow a replaced directory.
        if (Path.GetDirectoryName(Path.GetFullPath(Root)) != parent.TrimEnd(Path.DirectorySeparatorChar)
            || !Path.GetFileName(Root).StartsWith("the-order-interchange-", StringComparison.Ordinal))
            return;
        try
        {
            if ((File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0) return;
            var pending = new Stack<string>();
            pending.Push(Root);
            while (pending.TryPop(out var current))
                foreach (var dir in Directory.EnumerateDirectories(current))
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
                    pending.Push(dir);
                }
            Directory.Delete(Root, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class ImportJson
{
    internal const int MaximumDepth = 32;

    internal static JsonElement Parse(ReadOnlyMemory<byte> bytes, CancellationToken cancellation = default,
        bool allowUnderscoreType = false, int maxDepth = MaximumDepth)
    {
        var root = JsonElement.Parse(bytes.Span, new JsonDocumentOptions { MaxDepth = maxDepth });
        return Validate(root, cancellation, allowUnderscoreType);
    }

    internal static JsonElement Validate(JsonElement root, CancellationToken cancellation, bool allowUnderscoreType = false)
    {
        var nodes = 0;
        Check(root, ref nodes, allowUnderscoreType, cancellation);
        return root;
    }

    internal static JsonElement Parse(string text) => Parse(Encoding.UTF8.GetBytes(text));

    internal static void Check(JsonElement e, ref int nodes, bool allowUnderscoreType = false,
        CancellationToken cancellation = default)
    {
        if (++nodes % 512 == 0) cancellation.ThrowIfCancellationRequested();
        if (nodes > 3_000_000) throw new InvalidDataException("SOURCE_NODE_LIMIT");
        if (e.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in e.EnumerateObject())
            {
                if (p.Name.Length > 200 || p.Name is "$type" or "$values" || !allowUnderscoreType &&
                    p.Name == "_type" || !keys.Add(p.Name) || keys.Count > 10000)
                    throw new InvalidDataException("DUPLICATE_OR_TYPED_JSON_PROPERTY");
                Check(p.Value, ref nodes, allowUnderscoreType, cancellation);
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            if (e.GetArrayLength() > 10000) throw new InvalidDataException("SOURCE_ARRAY_LIMIT");
            foreach (var v in e.EnumerateArray())
                Check(v, ref nodes, allowUnderscoreType, cancellation);
        }
        else if (e.ValueKind == JsonValueKind.String && e.GetString()!.Length > 100000)
            throw new InvalidDataException("SOURCE_FIELD_TOO_LARGE");
    }

    internal static JsonElement At(this JsonElement e, string property) => e.ValueKind == JsonValueKind.Object &&
        e.TryGetProperty(property, out var v)
        ? v
        : default;

    internal static string Str(this JsonElement e, int max = 2000)
    {
        var value = e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? ""
            : e.ValueKind == JsonValueKind.String
                ? e.GetString()!
                : e.ValueKind == JsonValueKind.Number
                    ? e.GetRawText()
                    : throw new InvalidDataException("INVALID_TEXT_FIELD");
        if (value.Length > max || value.Contains('\0'))
            throw new InvalidDataException("SOURCE_FIELD_TOO_LARGE");
        return value;
    }

    internal static long Int(this JsonElement e, long max = 1_000_000_000_000) =>
        e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? 0
        : e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n) && n >= 0 && n <= max
            ? n
            : throw new InvalidDataException("INVALID_TIME_OR_COUNT");

    internal static IEnumerable<JsonElement> Items(this JsonElement e) =>
        e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? []
        : e.ValueKind == JsonValueKind.Array
            ? e.EnumerateArray()
            : throw new InvalidDataException("INVALID_ARRAY_FIELD");
}
