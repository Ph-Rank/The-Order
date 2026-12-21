using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using OpenMcdf;

namespace TheOrder.Infrastructure;

// Extract only the main story, never embedded objects or field instructions.
// A file named .doc may actually be a Rich Text Format document.
internal static class LegacyWordText
{
    public static string Doc(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith("{\\rtf"u8)) return Rtf(bytes);
        using var source = new MemoryStream(bytes, writable: false);
        using var root = RootStorage.Open(source, StorageModeFlags.LeaveOpen);
        var word = ReadStream(root, "WordDocument");
        var (tableName, start, length, characters) = ReadHeader(word);
        var table = ReadStream(root, tableName);
        if (start < 0 || length < 5 || start > table.Length - length)
            throw new InvalidDataException("Word 分段表无效。");

        var pieces = PieceTable(table.AsSpan(start, length));
        return VisibleText(ReadPieces(word, pieces, characters));
    }

    private static byte[] ReadStream(RootStorage root, string name)
    {
        using var stream = root.OpenStream(name);
        if (stream.Length > 64 * 1024 * 1024) throw new InvalidDataException("Word 数据流过大。");
        var value = new byte[checked((int)stream.Length)];
        stream.ReadExactly(value);
        return value;
    }

    // The file information block (FIB) contains two variable-length arrays
    // before its directory. Entry 33 locates the CLX in 0Table or 1Table.
    private static (string Table, int Offset, int Bytes, int Characters) ReadHeader(byte[] word)
    {
        ushort U16(int p)
        {
            if (p < 0 || p > word.Length - 2) throw new InvalidDataException("Word 头不完整。");
            return BinaryPrimitives.ReadUInt16LittleEndian(word.AsSpan(p));
        }
        int I32(int p)
        {
            if (p < 0 || p > word.Length - 4) throw new InvalidDataException("Word 头不完整。");
            return BinaryPrimitives.ReadInt32LittleEndian(word.AsSpan(p));
        }
        if (U16(0) != 0xa5ec || U16(2) < 0xc1 || (U16(10) & 0x8100) != 0)
            throw new InvalidDataException("不支持加密或 Word 97 之前的 DOC。");
        int longCountOffset = 34 + U16(32) * 2;
        int longs = U16(longCountOffset);
        int firstLong = longCountOffset + 2;
        int mainCharacters = I32(firstLong + 3 * 4);
        int directory = firstLong + longs * 4;
        if (U16(directory) < 34 || mainCharacters is < 0 or > LocalDocumentParser.MaximumCharacters)
            throw new InvalidDataException("Word 正文结构不受支持。");

        int clx = directory + 2 + 33 * 8;
        string tableName = (U16(10) & 0x200) == 0 ? "0Table" : "1Table";
        return (tableName, I32(clx), I32(clx + 4), mainCharacters);
    }

    // MS-DOC §2.4.1. Formatting records (1) precede the text piece table (2).
    private static ReadOnlySpan<byte> PieceTable(ReadOnlySpan<byte> clx)
    {
        while (!clx.IsEmpty && clx[0] == 1)
        {
            if (clx.Length < 3) throw new InvalidDataException();
            int size = 3 + BinaryPrimitives.ReadUInt16LittleEndian(clx[1..]);
            if (size > clx.Length) throw new InvalidDataException("Word 分段表缺失。");
            clx = clx[size..];
        }
        if (clx.Length < 5 || clx[0] != 2) throw new InvalidDataException("Word 分段表缺失。");
        int length = BinaryPrimitives.ReadInt32LittleEndian(clx[1..]);
        if (length < 4 || (length - 4) % 12 != 0 || length > clx.Length - 5)
            throw new InvalidDataException("Word 分段表长度无效。");
        return clx.Slice(5, length);
    }

    private static string ReadPieces(byte[] word, ReadOnlySpan<byte> pieces, int mainCharacters)
    {
        // N + 1 character positions followed by N eight-byte descriptors.
        int count = (pieces.Length - 4) / 12;
        var descriptors = pieces[((count + 1) * 4)..];
        var output = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            int start = BinaryPrimitives.ReadInt32LittleEndian(pieces[(i * 4)..]);
            int stop = BinaryPrimitives.ReadInt32LittleEndian(pieces[((i + 1) * 4)..]);
            if (start < 0 || stop < start) throw new InvalidDataException("Word 字符范围无效。");
            if (start >= mainCharacters) break;

            uint encoded = BinaryPrimitives.ReadUInt32LittleEndian(descriptors[(i * 8 + 2)..]);
            bool compressed = (encoded & 0x40000000) != 0;
            int offset = (int)(encoded & 0x3fffffff) / (compressed ? 2 : 1);
            int size = (Math.Min(stop, mainCharacters) - start) * (compressed ? 1 : 2);
            if (offset > word.Length - size) throw new InvalidDataException("Word 字符位置无效。");

            var encoding = compressed ? Encoding.GetEncoding(1252) : Encoding.Unicode;
            output.Append(encoding.GetString(word, offset, size));
        }
        return output.ToString();
    }

    private static string VisibleText(string story)
    {
        if (story.AsSpan().IndexOfAny('\u0013', '\a') < 0) return story;

        // A nested field result is visible only if its enclosing text was
        // visible. Save that fact at field entry instead of walking the stack
        // for every character in the document.
        var enclosing = new Stack<bool>();
        var result = new StringBuilder();
        bool visible = true;
        foreach (char c in story)
        {
            if (c == '\u0013')
            {
                enclosing.Push(visible);
                visible = false;
            }
            else if (c == '\u0014' && enclosing.Count > 0)
                visible = enclosing.Peek();
            else if (c == '\u0015' && enclosing.Count > 0)
                visible = enclosing.Pop();
            else if (visible)
                result.Append(c == '\a' ? '\t' : c);
        }
        return result.ToString();
    }

    public static string Rtf(byte[] bytes)
    {
        string input = Encoding.Latin1.GetString(bytes);
        var result = new StringBuilder();
        var stack = new Stack<(bool Skip, int Uc)>();
        bool skip = false;
        int uc = 1;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '{')
            {
                stack.Push((skip, uc));
                if (stack.Count > 256) throw new InvalidDataException("RTF 嵌套过深。");
                continue;
            }
            if (c == '}')
            {
                if (stack.TryPop(out var state)) (skip, uc) = state;
                continue;
            }
            if (c != '\\')
            {
                if (!skip && c is not ('\r' or '\n')) result.Append(c);
                continue;
            }
            if (++i >= input.Length) break;
            c = input[i];
            if (c is '\\' or '{' or '}')
            {
                if (!skip) result.Append(c);
                continue;
            }
            if (c == '*')
            {
                skip = true;
                continue;
            }
            if (c == '\'' && i + 2 < input.Length)
            {
                if (!skip && byte.TryParse(input.AsSpan(i + 1, 2), NumberStyles.HexNumber, null, out byte b))
                    result.Append(Encoding.GetEncoding(1252).GetString([b]));
                i += 2;
                continue;
            }
            var word = ReadControl(input, ref i, out int number);
            switch (word)
            {
                case "fonttbl" or "colortbl" or "stylesheet" or "info" or "pict" or "object" or
                     "header" or "footer" or "fldinst":
                    skip = true;
                    break;
                case "bin":
                    if (number < 0 || number > input.Length - i - 1) throw new InvalidDataException();
                    i += number;
                    break;
                case "uc":
                    uc = Math.Clamp(number, 0, 8);
                    break;
                case "par" or "line" or "row" when !skip:
                    result.Append('\n');
                    break;
                case "tab" or "cell" when !skip:
                    result.Append('\t');
                    break;
                case "u" when !skip:
                    result.Append((char)(ushort)number);
                    // Skip the ANSI fallback, without crossing a group boundary.
                    for (int f = 0; f < uc && i + 1 < input.Length && input[i + 1] is not ('{' or '}'); f++)
                        i++;
                    break;
            }
            if (result.Length > LocalDocumentParser.MaximumCharacters)
                throw new InvalidDataException("RTF 正文过长。");
        }
        return result.ToString();
    }

    // Leave i at the last consumed character, including an optional delimiter.
    private static ReadOnlySpan<char> ReadControl(string input, ref int i, out int number)
    {
        int start = i;
        while (i < input.Length && char.IsAsciiLetter(input[i])) i++;
        var word = input.AsSpan(start, i - start);
        int numberStart = i;
        if (i < input.Length && input[i] == '-') i++;
        while (i < input.Length && char.IsAsciiDigit(input[i])) i++;
        int.TryParse(input.AsSpan(numberStart, i - numberStart), out number);
        if (i >= input.Length || input[i] != ' ') i--;
        return word;
    }
}
