using System.Globalization;

namespace TheOrder.Infrastructure.Online;

internal static class HttpResponseLimits
{
    public static TimeSpan? ReadRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var value = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - now);
        if (value is null && response.Headers.TryGetValues("Retry-After", out var values)
            && double.TryParse(values.FirstOrDefault(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
            && double.IsFinite(seconds) && seconds >= 0) value = TimeSpan.FromSeconds(Math.Min(seconds, 86400));
        return value is null ? null : TimeSpan.FromSeconds(Math.Clamp(value.Value.TotalSeconds, 0, 86400));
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
            int count = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, available)), cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (count == 0) return output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
            if (output.Length + count > maximumBytes) throw tooLarge();
            output.Write(buffer, 0, count);
        }
    }
}
