using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace TheOrder.Platform.Windows;

// One IPv4 listener per sign-in. Only the HTTP framing and PKCE round-trip are
// shared. Issuer, client identity and grant/denial policies belong to the provider.
internal sealed class OAuthLoopback : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly string state = OAuthProof.RandomSecret();

    public string Verifier { get; } = OAuthProof.RandomSecret();
    public Uri Redirect { get; }

    public OAuthLoopback(string path)
    {
        listener.Server.ExclusiveAddressUse = true;
        try
        {
            listener.Start(4);
            Redirect = new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{path}");
        }
        catch
        {
            listener.Stop();
            throw;
        }
    }

    public void Dispose() => listener.Stop();

    public Uri Authorization(string endpoint, Dictionary<string, string> fields)
    {
        fields.Add("response_type", "code");
        fields.Add("redirect_uri", Redirect.AbsoluteUri);
        fields.Add("state", state);
        fields.Add("code_challenge", OAuthProof.Challenge(Verifier));
        fields.Add("code_challenge_method", "S256");
        return new(endpoint + "?" + string.Join('&',
            fields.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value))));
    }

    public async IAsyncEnumerable<Callback> ReceiveAsync(int maximum, int seconds,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        var buffer = new byte[maximum];
        for (int attempt = 0; attempt < 64; attempt++)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellation).ConfigureAwait(false);
            if (((IPEndPoint?)client.Client.RemoteEndPoint)?.Address.Equals(IPAddress.Loopback) != true)
                continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            await using var stream = client.GetStream();
            int length;
            try
            {
                length = await ReadHeaderAsync(stream, buffer, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }
            yield return Parse(Encoding.ASCII.GetString(buffer, 0, length), stream);
        }
    }

    private static async Task<int> ReadHeaderAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        int used = 0;
        while (used < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(used), token).ConfigureAwait(false);
            if (read == 0) break;
            int start = Math.Max(0, used - 3);
            used += read;
            int end = buffer.AsSpan(start, used - start).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return start + end + 4 < buffer.Length ? start + end + 4 : 0;
        }
        return 0;
    }

    private Callback Parse(string header, NetworkStream stream)
    {
        var lines = header.Split("\r\n");
        var first = lines[0].Split(' ');
        var hosts = lines.Where(x => x.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        string prefix = Redirect.AbsolutePath + "?";
        if (first is not ["GET", _, "HTTP/1.1"] || hosts.Length != 1 || hosts[0][5..].Trim() != Redirect.Authority
            || !first[1].StartsWith(prefix, StringComparison.Ordinal)
            || lines.Any(x => x.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase)
                || x.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) && x[15..].Trim() != "0"))
            return new(stream, null);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        static string Decode(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));
        try
        {
            foreach (string part in first[1][prefix.Length..].Split('&'))
            {
                var pair = part.Split('=', 2);
                if (!values.TryAdd(Decode(pair[0]), pair.Length == 2 ? Decode(pair[1]) : ""))
                    return new(stream, null, true);
            }
        }
        catch (UriFormatException)
        {
            return new(stream, null, true);
        }
        return new(stream, values.TryGetValue("state", out var returned) && OAuthProof.Same(state, returned)
            ? values
            : null);
    }

    internal readonly struct Callback(NetworkStream stream, Dictionary<string, string>? fields, bool malformed = false)
    {
        public Dictionary<string, string>? Fields { get; } = fields;
        public bool MalformedFields { get; } = malformed;

        public async Task ReplyAsync(string message, bool ok, bool html, CancellationToken cancellation)
        {
            var body = Encoding.UTF8.GetBytes(html
                ? "<!doctype html><meta charset=utf-8><title>The Order</title><p>" + message + "</p>"
                : message);
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {(ok ? "200 OK" : "400 Bad Request")}\r\n" +
                $"Content-Type: text/{(html ? "html" : "plain")}; charset=utf-8\r\n" +
                "Cache-Control: no-store\r\n" +
                "Content-Security-Policy: default-src 'none'; frame-ancestors 'none'\r\n" +
                "Referrer-Policy: no-referrer\r\n" +
                "Connection: close\r\n" +
                $"Content-Length: {body.Length}\r\n\r\n");
            try
            {
                await stream.WriteAsync(header, cancellation).ConfigureAwait(false);
                await stream.WriteAsync(body, cancellation).ConfigureAwait(false);
            }
            catch (IOException) { /* Closing a browser tab cannot invalidate a checked callback. */ }
        }
    }
}
