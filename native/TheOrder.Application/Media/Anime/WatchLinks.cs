using System.Globalization;

namespace TheOrder.Application;

// Lightweight, identity-bound link projection. Sources provide plain records;
// the renderer does not need to know which metadata provider supplied them.
public sealed record AnimeWatchIdentity(int? AniListId, string? BangumiId)
{
    public bool IsValid => (AniListId is > 0 || BangumiId is not null) && AniListId is null or > 0
        && (BangumiId is null || CatalogIds.IsNumber(BangumiId));

    public bool Matches(AnimeWatchIdentity other) => IsValid && other.IsValid
        && (AniListId is null || other.AniListId is null || AniListId == other.AniListId)
        && (BangumiId is null || other.BangumiId is null || BangumiId == other.BangumiId)
        && (AniListId is not null && AniListId == other.AniListId || BangumiId is not null &&
            BangumiId == other.BangumiId);
}

public enum WatchLinkKind { Playback, Information, Trailer, Store, Other }

public enum WatchLinkVerification { ProviderListed, PageIdentityChecked, UserSupplied }

public enum WatchLinkSort { BilibiliFirst, SourceOrder, PlatformName }

public sealed record WatchLinkEvidence(string Source, string Url, string Note, DateTimeOffset? ReviewedAtUtc = null,
    string? DataVersion = null);

public sealed record WatchLink(AnimeWatchIdentity Identity, string Platform, string Url, WatchLinkKind Kind,
    string[] Regions, WatchLinkVerification Verification, WatchLinkEvidence[] Sources, string? Notes = null);

public static class WatchLinks
{
    private static bool ValidMetadata(WatchLink link) => MediaFields.OptionalText(link.Notes, 1000)
        && MediaFields.Text(link.Platform, 100, false) && Enum.IsDefined(link.Kind) && Enum.IsDefined(link.Verification)
        && link.Regions is { Length: <= 64 } &&
        link.Regions.All(x => x is { Length: 2 } && x.All(c => char.IsAsciiLetterUpper(c)))
        && link.Sources is { Length: > 0 and <= 8 }
        && link.Sources.All(x => x is not null && MediaFields.Text(x.Source, 100, false) && MediaLinks.SafeUrl(x.Url) &&
            MediaFields.Text(x.Note, 2000) && MediaFields.OptionalText(x.DataVersion, 160));

    public static string PlatformKey(WatchLink link)
    {
        var host = new Uri(link.Url).IdnHost;
        return host is "bilibili.com" or "www.bilibili.com" ? "bilibili" : link.Platform.ToLowerInvariant();
    }

    public static WatchLinkKind Classify(string url, WatchLinkKind declared)
    {
        return MediaLinks.TryParse(url, out var uri) ? Classify(uri, declared) : WatchLinkKind.Other;
    }

    private static WatchLinkKind Classify(Uri uri, WatchLinkKind declared)
    {
        if (uri.Host is "bilibili.com" or "www.bilibili.com")
        {
            if (uri.AbsolutePath.StartsWith("/bangumi/media/", StringComparison.Ordinal))
                return WatchLinkKind.Information;
            if (uri.AbsolutePath.StartsWith("/bangumi/play/", StringComparison.Ordinal))
                return declared == WatchLinkKind.Playback ? declared : WatchLinkKind.Other;
            // A user-uploaded video is not automatically a licensed full episode.
            if (declared == WatchLinkKind.Playback) return WatchLinkKind.Other;
        }
        return declared;
    }

    private static string ResourceKey(Uri uri, WatchLinkKind kind)
    {
        if (uri.Host is "bilibili.com" or "www.bilibili.com")
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            if (segments is ["bangumi", "play", var token] && token.Length > 2 && token[..2] is "ss" or "ep"
                && long.TryParse(token[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                number > 0 && token[2..] == number.ToString(CultureInfo.InvariantCulture))
                return kind + ":bilibili:" + token;
        }
        return kind + ":" + MediaLinks.ExternalResourceKey(uri, preserveFragment: false);
    }

    public static WatchLink[] Merge(AnimeWatchIdentity identity, IEnumerable<WatchLink> input,
        WatchLinkSort sort = WatchLinkSort.BilibiliFirst)
    {
        if (!identity.IsValid || !Enum.IsDefined(sort)) return [];
        var output = new Dictionary<string, WatchLink>(StringComparer.Ordinal);
        foreach (var raw in input.Take(128))
        {
            if (raw?.Identity is null || !identity.Matches(raw.Identity) ||
                !MediaLinks.TryParse(raw.Url, out var uri) || !ValidMetadata(raw))
                continue;
            var kind = Classify(uri, raw.Kind);
            var link = kind == raw.Kind ? raw : raw with { Kind = kind };
            var key = ResourceKey(uri, kind);
            if (!output.TryGetValue(key, out var old))
            {
                if (output.Count < 64) output.Add(key, link);
                continue;
            }
            // Page correspondence is stronger evidence than a provider listing,
            // but neither state means that current playback rights were checked.
            var stronger = link.Verification == WatchLinkVerification.PageIdentityChecked ? link : old;
            output[key] = stronger with
            {
                Sources = old.Sources.Concat(link.Sources).DistinctBy(x => (x.Source, x.Url, x.Note, x.DataVersion))
                    .Take(8).ToArray(),
                Regions = old.Regions.Concat(link.Regions).Distinct().Take(64).ToArray()
            };
        }
        var items = output.Values.AsEnumerable();
        return sort switch
        {
            WatchLinkSort.BilibiliFirst => MediaLinks.OrderPlatforms(items, PlatformKey, ["bilibili"], false).ToArray(),
            WatchLinkSort.PlatformName => MediaLinks.OrderPlatforms(items, x => x.Platform, [], true).ToArray(),
            _ => items.ToArray()
        };
    }
}
