using System.Text;

namespace TheOrder.Application;

[Flags]
public enum GameChatStyle { Bold = 1, Italic = 2, Code = 4, Link = 8, Strike = 16, Heading = 32 }

public sealed record GameChatSpan(int Offset, int Length, GameChatStyle Style);

// Separate from the guide document: streaming a reply must not copy a guide or
// its page bitmap on every token. Offsets are shared with GuideChat.hpp.
public static class GameChatWire
{
    public const int Magic = 0x54414348, Version = 2, Header = 256, Input = 256, InputBytes = 16384,
        Draft = Input + InputBytes, State = Draft + InputBytes, StateBytes = 1048576,
        Pixels = State + StateBytes, PixelBytes = 8388608, MaximumBytes = Pixels + PixelBytes;
    public const int MaxModels = 512, MaxMessageCharacters = 40000, MaxSpans = 2048;
    public const string ContinuationNotice = "\n\n（长回复可在主程序继续阅读）";

    private static void Text(BinaryWriter writer, string value, int max)
    {
        var text = MediaFields.Prefix(value.Replace("\0", "").AsSpan(), max);
        writer.Write(Encoding.UTF8.GetByteCount(text));
        writer.Write(text);
    }

    // The renderer caches the encoded record alongside the immutable source message.
    public static byte[] EncodeLine(GameChatLine item)
    {
        bool truncated = item.Text.Length > MaxMessageCharacters;
        string body = truncated
            ? MediaFields.Prefix(item.Text, MaxMessageCharacters - 40) + ContinuationNotice
            : item.Text;
        var byteText = Encoding.UTF8.GetBytes(body.Replace("\0", ""));
        // Leave space for metadata so the next int does not double a large message buffer.
        using var buffer = new MemoryStream(byteText.Length + 64);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        Text(writer, item.Role, 16);
        writer.Write(byteText.Length);
        writer.Write(byteText);
        Text(writer, item.Meta, 300);
        var spans = truncated || body.Contains('\0') ? [] : ValidSpans(item.Styles, byteText);
        writer.Write(spans.Count);
        foreach (var span in spans)
        {
            writer.Write(span.Offset);
            writer.Write(span.Length);
            writer.Write((int)span.Style);
        }
        return buffer.ToArray();
    }

    public static void Write(MemoryStream buffer, GameChatState state)
    {
        if (state.Models.Length > MaxModels)
            throw new InvalidDataException("Game chat model list exceeds its limit");
        buffer.SetLength(0);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        Text(writer, state.Status, 300);
        Text(writer, state.Model, 160);
        Text(writer, state.Effort, 16);
        writer.Write(state.Busy ? 1 : 0);
        writer.Write(state.ImageInput ? 1 : 0);
        writer.Write(state.Search ? 1 : 0);
        writer.Write(state.Spoiler ? 1 : 0);
        writer.Write(state.Models.Length);
        foreach (var model in state.Models) Text(writer, model, 180);

        // Keep the longest complete suffix that fits. Never serialize and discard a whole
        // history repeatedly when one more streamed token crosses the shared-memory bound.
        var lines = state.Messages;
        long remaining = StateBytes - buffer.Position - sizeof(int);
        int first = lines.Length;
        while (first > 0 && lines[first - 1].Length <= remaining)
        {
            first--;
            remaining -= lines[first].Length;
        }
        if (remaining < 0 || first == lines.Length && first != 0)
            throw new InvalidDataException("Game chat projection too large");
        writer.Write(lines.Length - first);
        for (int i = first; i < lines.Length; i++) writer.Write(lines[i]);
    }

    private static List<GameChatSpan> ValidSpans(GameChatSpan[]? spans, byte[] text)
    {
        var result = new List<GameChatSpan>();
        if (spans is null) return result;
        int previous = 0;
        foreach (var span in spans.Take(MaxSpans))
        {
            if (span.Offset < previous || span.Offset >= text.Length || span.Length <= 0 ||
                span.Length > text.Length - span.Offset
                || (int)span.Style is <= 0 or > 63)
                continue;
            int end = span.Offset + span.Length;
            if (!Boundary(span.Offset) || !Boundary(end)) continue;
            result.Add(span);
            previous = end;
        }
        return result;

        bool Boundary(int index) => index == text.Length || (text[index] & 0xc0) != 0x80;
    }
}

public sealed record GameChatLine(string Role, string Text, string Meta = "", GameChatSpan[]? Styles = null);

public sealed record GameChatState(string Status, string Model, string Effort, bool Busy, bool ImageInput,
    bool Search, bool Spoiler, string[] Models, byte[][] Messages);
