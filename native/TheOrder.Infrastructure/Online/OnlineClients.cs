using System.Net;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Online;

// Every call creates a distinct pool. Session owners dispose these clients.
// Public media uses the system route. Untrusted cover hosts still use RemoteCoverSource's checked socket.
public static class OnlineClients
{
    internal static readonly string UserAgent =
        $"TheOrder/{AppReleaseIdentity.Version} (+https://github.com/Ph-Rank/The-Order)";

    public static HttpClient CreateCatalog() => Pooled(4);
    public static HttpClient CreatePlayground() => Pooled(3);
    public static HttpClient CreateMedia() => Pooled(2);
    internal static HttpClient Pooled(int connections) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxConnectionsPerServer = connections,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    })
    { Timeout = Timeout.InfiniteTimeSpan };
}
