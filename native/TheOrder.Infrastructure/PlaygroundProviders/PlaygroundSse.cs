using System.Runtime.CompilerServices;
using System.Text;

namespace TheOrder.Infrastructure.PlaygroundProviders;

// All supported providers carry the event type inside the JSON data. Ignore SSE
// metadata, but enforce the same line limit on every field (including comments).
internal static class PlaygroundSse
{
    private const int MaximumLine = 2 * 1024 * 1024;
    private const int MaximumEvent = 2 * 1024 * 1024;
    private const int MaximumResponse = 8 * 1024 * 1024;

    public static async IAsyncEnumerable<string> ReadAsync(TextReader reader, ReadOnlyMemory<char> prefix,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        var buffer = new char[4096];
        prefix.CopyTo(buffer);
        int count = prefix.Length;
        var pendingLine = new StringBuilder();
        var data = new StringBuilder();
        bool hasData = false, afterCr = false;
        int total = 0;

        // Read bounded chunks. ReadLineAsync would buffer an entire arbitrary
        // line before we could check its length.
        if (count == 0) count = await reader.ReadAsync(buffer, cancellation).ConfigureAwait(false);
        while (count > 0)
        {
            int start = total == 0 && buffer[0] == '\ufeff' ? 1 : 0;
            total += count;
            if (total > MaximumResponse) throw new InvalidDataException("SSE size limit");

            while (start < count)
            {
                if (afterCr)
                {
                    afterCr = false;
                    if (buffer[start] == '\n')
                    {
                        start++;
                        continue;
                    }
                }

                int separator = buffer.AsSpan(start, count - start).IndexOfAny('\r', '\n');
                int length = separator < 0 ? count - start : separator;
                int lineLength = pendingLine.Length + length;
                if (lineLength > MaximumLine) throw new InvalidDataException("SSE line limit");
                if (separator < 0)
                {
                    pendingLine.Append(buffer, start, length);
                    break;
                }

                if (lineLength == 0)
                {
                    if (hasData)
                    {
                        yield return data.ToString();
                        data.Clear();
                        hasData = false;
                    }
                }
                else if (pendingLine.Length == 0)
                    AppendField(buffer.AsSpan(start, length));
                else
                {
                    pendingLine.Append(buffer, start, length);
                    AppendField(pendingLine.ToString());
                    pendingLine.Clear();
                }
                start += length;
                afterCr = buffer[start++] == '\r';
            }
            count = await reader.ReadAsync(buffer, cancellation).ConfigureAwait(false);
        }

        // Even valid JSON in a partial frame lacks its dispatch boundary.
        if (pendingLine.Length != 0 || hasData) throw new InvalidDataException("Truncated SSE frame");

        void AppendField(ReadOnlySpan<char> line)
        {
            int colon = line.IndexOf(':');
            var name = colon < 0 ? line : line[..colon];
            if (!name.SequenceEqual("data")) return;
            var value = colon < 0 ? default : line[(colon + 1)..];
            if (value.StartsWith(" ", StringComparison.Ordinal)) value = value[1..];
            if (hasData) data.Append('\n');
            data.Append(value);
            hasData = true;
            if (data.Length > MaximumEvent) throw new InvalidDataException("SSE event limit");
        }
    }
}
