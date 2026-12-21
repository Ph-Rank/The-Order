using System.Diagnostics.CodeAnalysis;

namespace TheOrder.Application;

// Generic outbound links in public metadata. Never use these checks to authorize a network fetch.
public static class MediaLinks
{
    private static readonly string[] PrivateSuffixes = [".local", ".localhost", ".internal", ".invalid", ".test"];

    // Shared display ordering; preferences never remove valid links.
    public static IEnumerable<T> OrderPlatforms<T>(IEnumerable<T> input, Func<T, string> platform,
        string[] preferred, bool alphabetic)
        => alphabetic ? input.OrderBy(platform, StringComparer.CurrentCulture)
            : preferred.Length > 0 ? input.OrderBy(x =>
            {
                var n = Array.IndexOf(preferred, platform(x));
                return n < 0 ? preferred.Length : n;
            }) : input;

    public static bool SafeUrl(string? value) => TryParse(value, out _);

    public static bool TryParse(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (value is not { Length: > 0 and <= 2048 } || value.Any(char.IsControl) ||
            !Uri.TryCreate(value, UriKind.Absolute, out uri)
            || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.IsLoopback ||
            uri.HostNameType != UriHostNameType.Dns)
            return false;
        var host = uri.IdnHost;
        return host.Contains('.') && !host.EndsWith('.') && !PrivateSuffixes.Any(host.EndsWith)
            && !value.Contains('\\');
    }

    // Shared by watch and book links. Opening always uses the original URL.
    public static string ExternalResourceKey(string url, bool preserveFragment = true, bool preserveTag = false)
    {
        return ExternalResourceKey(new Uri(url), preserveFragment, preserveTag);
    }

    internal static string ExternalResourceKey(Uri uri, bool preserveFragment, bool preserveTag = false)
    {
        // Only tracking fields are ignored; unknown query parameters, paths and
        // episode IDs remain distinct. Never deduplicate by title or site name.
        var query = QueryWithoutTracking(uri, key => key is "spm_id_from" or "spm_from" ||
            !preserveTag && key == "tag");
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + query + (preserveFragment ? uri.Fragment : "");
    }

    internal static string QueryWithoutTracking(Uri uri, Func<string, bool> ignore)
    {
        if (uri.Query.Length == 0) return "";
        var query = string.Join('&', uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(item =>
            !item.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) && !ignore(item.Split('=', 2)[0])));
        return query.Length == 0 ? "" : "?" + query;
    }
}
