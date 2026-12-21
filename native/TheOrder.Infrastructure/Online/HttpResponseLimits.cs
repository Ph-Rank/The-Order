using System.Globalization;
using System.Net.Http.Headers;

namespace TheOrder.Infrastructure.Online;

internal static class HttpResponseLimits
{
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);

    // JsonDocument can defer string decoding. Reject malformed UTF-8 even in fields the mapper skips.
    internal static JsonDocument ParseStrictJson(byte[] bytes, int maxDepth = 64)
    {
        _ = StrictUtf8.GetCharCount(bytes);
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = maxDepth });
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maximum, CancellationToken cancellation)
    {
        try
        {
            return await ReadBodyAsync(content, maximum,
                static () => new OnlineException(OnlineFailure.ResponseTooLarge), cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or HttpRequestException)
        {
            throw new OnlineException(OnlineFailure.InvalidResponse);
        }
    }

    // Some catalog endpoints also send fractional seconds. Both the immediate
    // retry budget and the per-account queue must interpret those identically.
    public static TimeSpan? ReadRetryAfter(HttpResponseHeaders headers, DateTimeOffset now,
        double fractionalLimit = 86400)
    {
        if (headers.RetryAfter is { } typed) return typed.Delta ?? typed.Date - now;
        if (!headers.TryGetValues("Retry-After", out var values)
            || !double.TryParse(values.FirstOrDefault(), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds) || seconds < 0)
            return null;
        seconds = Math.Min(seconds, fractionalLimit);
        return seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }

    public static async Task<byte[]> ReadBodyAsync(HttpContent content, int maximumBytes,
        Func<Exception> tooLarge, CancellationToken cancellation)
    {
        if (content.Headers.ContentLength > maximumBytes) throw tooLarge();
        await using var input = await content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        // Short, accurately sized replies can return their original buffer. A header alone
        // must not cause a multi-megabyte allocation before any bytes have arrived.
        using var output = new MemoryStream((int)Math.Min(content.Headers.ContentLength ?? 0, 16384));
        var buffer = new byte[16384];
        while (true)
        {
            int available = maximumBytes + 1 - (int)output.Length;
            int count = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, available)),
                cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (count == 0)
                return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
            if (output.Length + count > maximumBytes) throw tooLarge();
            output.Write(buffer, 0, count);
        }
    }
}
