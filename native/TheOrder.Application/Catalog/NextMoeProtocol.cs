namespace TheOrder.Application;

public static class NextMoeProtocol
{
    // Search and entity endpoints allow a bare cur_. Feeds need a suffix.
    public static bool PageCursor(string value) => value.Length <= 512 &&
        value.StartsWith("cur_", StringComparison.Ordinal);

    public static bool FeedCursor(string value) => value.Length > 4 && PageCursor(value);

    // Releases, walkthroughs and personal records accept only this alphabet.
    public static bool StrictCursor(string? value)
    {
        if (value is null) return true;
        if (!FeedCursor(value)) return false;
        foreach (char c in value.AsSpan(4))
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '~' or '-')) return false;
        return true;
    }

    // Parse a supported browsing link into an ID. Never request the supplied URL.
    public static bool TryParseWork(string? value, out string id)
    {
        id = "";
        var input = value?.Trim();
        if (CatalogIds.IsCanonicalNextMoe(input))
        {
            id = input;
            return true;
        }
        if (input is { Length: > 1 } && input[0] == '#' && CatalogIds.IsCanonicalNextMoe(input[1..]))
        {
            id = input[1..];
            return true;
        }
        if (input is not { Length: <= 2048 } || input.Contains('%') || input.Contains('\\')
            || !Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            input != uri.AbsoluteUri)
            return false;
        var prefix = uri.Host switch
        {
            "www.kungal.com" or "kungal.com" => "/galgame/",
            "api.nextmoe.dev" => "/v2/catalog/works/",
            _ => ""
        };
        if (prefix.Length == 0 || !uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var part = uri.AbsolutePath[prefix.Length..].TrimEnd('/');
        if (!CatalogIds.IsCanonicalNextMoe(part)
            || uri.AbsolutePath != prefix + part && uri.AbsolutePath != prefix + part + "/")
            return false;
        id = part;
        return true;
    }
}
