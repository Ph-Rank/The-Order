using System.Buffers.Binary;
using System.Text;

namespace TheOrder.Infrastructure.Recognition;

public sealed partial class LocalEvidenceParser
{
    private static InvalidDataException Invalid() => new("程序版本资源超出边界或格式无效。");

    private static bool Range(long offset, long length, long size) => offset >= 0 && length >= 0 &&
        offset <= size && length <= size - offset;

    private static ushort U16(byte[] b, int p) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p, 2));

    private static uint U32(byte[] b, int p) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p, 4));

    private sealed record Fields(List<string> Products, List<string> Descriptions, List<string> Companies,
        List<string> OriginalNames);

    // A seekable byte reader, never the Windows loader. All offsets and aggregate reads are bounded.
    private sealed class VersionResources(Stream stream, CancellationToken cancellation)
    {
        private const int Limit = 1024 * 1024;
        private const uint DirectoryBit = 0x80000000;
        private readonly Dictionary<(long Offset, int Size), byte[]> reads = [];
        private readonly HashSet<long> visited = [];
        private int total;
        private long resourceSize;
        private long resourceRva;
        private byte[] table = [];

        public (List<byte[]> Raw, Fields[] Legacy, Fields[] Canonical)? ReadVersions()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!stream.CanRead || !stream.CanSeek) throw Invalid();
            if (!ReadHeaders()) return null;
            var version = Directory(0).FirstOrDefault(entry => entry.Name == 16); // RT_VERSION
            if (version.Name == 0) return null;
            if ((version.Target & DirectoryBit) == 0) throw Invalid();

            // Keep the legacy fingerprint's on-disk order. Recognition sorts before applying the cap.
            // Both traversals share one read budget. Reuse decoded strings for identical selections.
            var root = version.Target & ~DirectoryBit;
            var raw = Resources(root, canonical: false);
            var legacy = raw.Select(data => ParseVersion(data, cancellation)).ToArray();
            var canonical = Resources(root, canonical: true);
            cancellation.ThrowIfCancellationRequested();
            var parsed = raw.SequenceEqual(canonical)
                ? legacy
                : canonical.Select(data => ParseVersion(data, cancellation)).ToArray();
            return (raw, legacy, parsed);
        }

        private bool ReadHeaders()
        {
            if (stream.Length < 2) return false;
            var dos = Read(0, (int)Math.Min(64, stream.Length));
            if (dos[0] != 0x4d || dos[1] != 0x5a) return false;
            if (dos.Length < 64) throw Invalid();
            uint peOffset = U32(dos, 60);
            if (peOffset < 64 || peOffset > 64 * 1024) throw Invalid();
            var header = Read(peOffset, 24);
            if (U32(header, 0) != 0x4550) throw Invalid();
            int sectionCount = U16(header, 6), optionalSize = U16(header, 20);
            if (sectionCount is < 1 or > 96 || optionalSize is < 112 or > 4096) throw Invalid();
            var optional = Read(peOffset + 24L, optionalSize);
            int directoryStart = U16(optional, 0) switch { 0x10b => 96, 0x20b => 112, _ => -1 };
            if (directoryStart < 0 || optionalSize < directoryStart + 24) throw Invalid();
            if (U32(optional, directoryStart - 4) < 3) return false;
            resourceRva = U32(optional, directoryStart + 16);
            resourceSize = U32(optional, directoryStart + 20);
            if (resourceRva == 0 || resourceSize == 0) return false;
            if (resourceSize < 16 || !Range(resourceRva, resourceSize, 0x100000000)) throw Invalid();
            table = Read(peOffset + 24L + optionalSize, sectionCount * 40);
            return true;
        }

        private long FileOffset(long rva, int length)
        {
            if (!Range(rva, length, 0x100000000)) throw Invalid();
            long offset = -1;
            for (int i = 0; i < table.Length / 40; i++)
            {
                long address = U32(table, i * 40 + 12), rawSize = U32(table, i * 40 + 16),
                    rawOffset = U32(table, i * 40 + 20);
                if (!Range(rva - address, length, rawSize)) continue;
                if (offset != -1) throw Invalid();
                offset = rawOffset + rva - address;
            }
            if (!Range(offset, length, stream.Length)) throw Invalid();
            return offset;
        }

        private byte[] Relative(long offset, int size)
        {
            if (!Range(offset, size, resourceSize)) throw Invalid();
            return Read(FileOffset(resourceRva + offset, size), size);
        }

        private (uint Name, uint Target)[] Directory(long offset)
        {
            if (visited.Count >= 32 || !visited.Add(offset)) throw Invalid();
            var h = Relative(offset, 16);
            int count = U16(h, 12) + U16(h, 14);
            if (count > 256) throw Invalid();
            var bytes = Relative(offset + 16, count * 8);
            return Enumerable.Range(0, count).Select(i => (U32(bytes, i * 8), U32(bytes, i * 8 + 4))).ToArray();
        }

        private List<byte[]> Resources(uint root, bool canonical)
        {
            visited.Clear();
            visited.Add(0);
            var result = new List<byte[]>();
            int resourceBytes = 0;
            IEnumerable<(uint Name, uint Target)> Selected(long offset)
            {
                var entries = Directory(offset);
                // Numeric resource/language identity, then offset as a deterministic tie breaker.
                return (canonical
                    ? entries.OrderBy(e => e.Name).ThenBy(e => e.Target)
                    : entries.AsEnumerable()).Take(4);
            }
            foreach (var name in Selected(root))
            {
                if ((name.Target & DirectoryBit) == 0) throw Invalid();
                foreach (var language in Selected(name.Target & ~DirectoryBit))
                {
                    if ((language.Target & DirectoryBit) != 0) throw Invalid();
                    var data = Relative(language.Target, 16);
                    long size = U32(data, 4);
                    if (size < 8 || size > Limit || resourceBytes + size > Limit) throw Invalid();
                    resourceBytes += (int)size;
                    result.Add(Read(FileOffset(U32(data, 0), (int)size), (int)size));
                }
            }
            return result;
        }

        private byte[] Read(long offset, int size)
        {
            cancellation.ThrowIfCancellationRequested();
            if (reads.TryGetValue((offset, size), out var cached)) return cached;
            if (!Range(offset, size, stream.Length) || size > Limit || total + size > Limit + 64 * 1024)
                throw Invalid();
            total += size;
            var bytes = new byte[size];
            stream.Position = offset;
            for (int n = 0; n < size;)
            {
                cancellation.ThrowIfCancellationRequested();
                int count = stream.Read(bytes, n, size - n);
                if (count == 0) throw Invalid();
                n += count;
            }
            reads.Add((offset, size), bytes);
            return bytes;
        }
    }

    private static readonly UnicodeEncoding VersionDecoder = new(false, false, true);

    private static Fields ParseVersion(byte[] bytes, CancellationToken cancellation)
    {
        var fields = new Fields([], [], [], []);
        int blocks = 0;
        var path = new string[3]; // root, StringFileInfo and the language/code page

        static int Align(int value) => (value + 3) & ~3;
        int Block(int offset, int end, int depth)
        {
            cancellation.ThrowIfCancellationRequested();
            if (++blocks > 1024 || depth > 5 || !Range(offset, 6, end)) throw Invalid();
            int length = U16(bytes, offset), valueLength = U16(bytes, offset + 2), type = U16(bytes, offset + 4);
            if (length < 8 || !Range(offset, length, end) || type > 1) throw Invalid();
            int blockEnd = offset + length, cursor = offset + 6;
            while (cursor + 2 <= blockEnd && cursor - offset < 520 && U16(bytes, cursor) != 0)
                cursor += 2;
            if (cursor + 2 > blockEnd || U16(bytes, cursor) != 0) throw Invalid();
            string key = VersionDecoder.GetString(bytes, offset + 6, cursor - offset - 6);
            if (depth == 0 && key != "VS_VERSION_INFO") throw Invalid();
            if (depth < path.Length) path[depth] = key;

            cursor = Align(cursor + 2);
            int valueBytes = valueLength * (type == 1 ? 2 : 1);
            bool stringLeaf = depth == 3 && path[1] == "StringFileInfo" && Match(path[2], @"^[0-9a-f]{8}$", true)
                && type == 1;
            // Some resource tools write a String's wValueLength in bytes instead of WORDs. Accept that
            // reading only when the byte count itself fits this leaf; any other overflow stays invalid.
            if (stringLeaf && valueBytes > 0 && !Range(cursor, valueBytes, blockEnd) &&
                Range(cursor, valueLength, blockEnd))
                valueBytes = valueLength & ~1;
            if (valueBytes > 0 && !Range(cursor, valueBytes, blockEnd)) throw Invalid();
            if (stringLeaf)
            {
                var target = key switch
                {
                    "ProductName" => fields.Products,
                    "FileDescription" => fields.Descriptions,
                    "CompanyName" => fields.Companies,
                    "OriginalFilename" => fields.OriginalNames,
                    _ => null
                };
                target?.Add(CleanResource(VersionDecoder.GetString(bytes, cursor, valueBytes)));
            }

            cursor = Align(cursor + valueBytes);
            while (cursor + 6 <= blockEnd)
            {
                if (U16(bytes, cursor) == 0)
                {
                    if (bytes.AsSpan(cursor, blockEnd - cursor).ContainsAnyExcept((byte)0)) throw Invalid();
                    break;
                }
                cursor = Align(Block(cursor, blockEnd, depth + 1));
            }
            return blockEnd;
        }
        Block(0, bytes.Length, 0);
        return fields;
    }
}
