using System.Text;

namespace TheOrder.Application;

public sealed record IgdbExternal(string Source, string Id);

public sealed record IgdbVideo(int Id, int GameId, string VideoId, string Name)
{
    public string? OriginalName { get; init; }
}

public sealed record IgdbGame(int Id, string Name, string[] Aliases, string[] Developers, string[] Platforms,
    string? ReleaseDate, string Kind, int? VersionParent, int[] Remakes, int[] Remasters,
    IgdbExternal[] ExternalIds, IgdbVideo[] Videos)
{
    public int? ParentGame { get; init; }
}

public sealed record IgdbResult(IgdbGame[] Games, bool Complete, DateTimeOffset FetchedAtUtc);

public sealed record GameVideoQuery(string Title, string? SteamId = null, int? Id = null);

public sealed record GameVideoSource(string GameId, string? WorkId, string Title, string[] Aliases, string[] Developers,
    string? ReleaseDate, int[] ExplicitIds, string? SteamId)
{
    public string? InstallationSteamId { get; init; }
    public string Fingerprint => Sha256Hex.Json(new { GameId, WorkId, ExplicitIds, SteamId });
    public bool CatalogWork { get; init; }

    // A catalog Steam link can later become evidence from an actual installation.
    // That changes the lookup, not the persisted key of an existing manual decision.
    public bool SameLookup(GameVideoSource? other) => other is not null && CatalogWork == other.CatalogWork
        && GameId == other.GameId && WorkId == other.WorkId && SteamId == other.SteamId
        && InstallationSteamId == other.InstallationSteamId && ExplicitIds.AsSpan().SequenceEqual(other.ExplicitIds);

    private MediaIdentityReference DecisionSource => CatalogWork
        ? new("NextMoe", "Work", GameId)
        : new("Native", "LibraryEntry", GameId);
    public MediaIdentityContext Context => new(new(DecisionSource, MediaIdentityPurpose.GameVideo, "Game"),
        Fingerprint, "Work", "GAME");

    public MediaIdentityContext VideoContext(int id) => new(new(DecisionSource, MediaIdentityPurpose.GameVideoSelection,
        id > 0 ? "IGDB:" + id : "Manual"), Fingerprint, "WorkVideo", "YouTube");

    public static GameVideoSource FromCatalog(WorkMetadata work) => From(work.Id, work) with { CatalogWork = true };

    public static GameVideoSource FromEntry(LibraryEntry entry, WorkMetadata? work)
    {
        var selected = LaunchSelection.Preferred(entry.Installations, entry.PreferredInstallationId);
        return From(entry.Id, work, selected?.SteamAppId is { } app ? [app] : []);
    }

    public static GameVideoSource From(string id, WorkMetadata? work, IEnumerable<string>? installedSteamIds = null)
    {
        var refs = work?.References ?? [];
        var ids = refs.Where(x => x.Source.Equals("igdb", StringComparison.OrdinalIgnoreCase) &&
            GameVideos.ValidId(x.Id)).Select(x => int.Parse(x.Id)).Distinct().Order().ToArray();
        var installed = (installedSteamIds ?? []).Where(GameVideos.ValidId).Distinct().ToArray();
        var linked = refs.Where(x => x.Source.Equals("steam", StringComparison.OrdinalIgnoreCase) &&
            GameVideos.ValidId(x.Id)).Select(x => x.Id).Distinct().ToArray();
        var steam = installed.Length == 1
            ? installed[0]
            : installed.Length == 0 && linked.Length == 1 ? linked[0] : null;
        var original = work?.OriginalTitle is { Length: > 0 } name ? name : work?.Title ?? "";
        var evidence = (work?.TitleEvidence ?? [])
            .Where(x => !x.IsMachine && x.Kind is "official" or "alias" or "latin")
            .ToArray();
        var excluded = (work?.TitleEvidence ?? []).Where(x => x.IsMachine || x.Kind == "abbreviation")
            .Select(x => x.Text).Except(evidence.Select(x => x.Text)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var english = evidence.Where(x => x.Language is { } lang && (lang.Equals("en",
            StringComparison.OrdinalIgnoreCase) || lang.StartsWith("en-", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(x => x.Kind == "official" ? 0 : 1).Select(x => x.Text);
        var aliases = (work?.Aliases ?? []).Where(x => !excluded.Contains(x)).ToArray();
        bool Latin(string x) => x.Count(c => char.IsLetter(c) && c <= '\u024F') >= 4 &&
            !x.Any(c => char.IsLetter(c) && c > '\u024F');
        var first = english.FirstOrDefault(x => x.Length is > 0 and <= 200)
            ?? (Latin(original) ? original : aliases.FirstOrDefault(Latin)) ?? original;
        var names = new[] { first, original }.Concat(english)
            .Concat(evidence.Where(x => x.Language is "ja" or "ja-JP").Select(x => x.Text))
            .Concat(aliases).Concat([work?.Title ?? ""]).Where(x => x.Length is > 0 and <= 200)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToArray();
        return new(id, work?.Id, names.FirstOrDefault() ?? "", names.Skip(1).ToArray(),
            work?.Developers.ToArray() ?? [], work?.ReleaseDate, ids, steam)
        { InstallationSteamId = installed.Length == 1 ? installed[0] : null };
    }
}

public sealed class GameVideoException(string code) : IOException(code)
{
    public string Code { get; } = code;

    public string UserMessage => Code switch
    {
        "unconfigured" => "游戏影像服务尚未配置；这不代表此游戏没有影像。",
        "authentication" => "游戏影像服务的开发者认证暂不可用，请稍后重试，无需登录 Twitch。",
        "rate_limited" => "游戏影像服务暂时繁忙，请稍后重试。",
        "timeout" => "读取游戏影像超时，请重试。",
        _ => "暂时无法读取游戏影像，请重试；本地游戏与资料仍可使用。"
    };
}

public interface IGameVideoProvider
{
    Task<IgdbResult> QueryAsync(GameVideoQuery query, CancellationToken cancellation);
}

public interface IGameVideoCache
{
    Task<IgdbResult?> ReadAsync(string key, CancellationToken cancellation);

    Task WriteAsync(string key, IgdbResult value, CancellationToken cancellation);
}

public static class GameVideos
{
    public static bool ValidId(string? id) => int.TryParse(id, out var n) && n > 0 &&
        id == n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static bool Valid(IgdbGame? game) => game is
    {
        Id: > 0, Aliases.Length: <= 32,
        Developers.Length: <= 32, Platforms.Length: <= 32, Remakes.Length: <= 32, Remasters.Length: <= 32,
        ExternalIds.Length: <= 64, Videos.Length: <= 32
    }
        && MediaFields.Text(game.Name, 500, false) && MediaFields.Text(game.Kind, 100, false)
        && game.Aliases.Concat(game.Developers).Concat(game.Platforms).All(x => MediaFields.Text(x, 500, false))
        && (game.ReleaseDate is null || DateOnly.TryParseExact(game.ReleaseDate, "yyyy-MM-dd", out _))
        && (game.VersionParent is null or > 0) && (game.ParentGame is null or > 0) &&
        game.ParentGame != game.Id && game.Remakes.Concat(game.Remasters).All(x => x > 0)
        && game.ExternalIds.All(x => x is not null && MediaFields.Text(x.Source, 100, false) &&
            MediaFields.Text(x.Id, 100, false))
        && game.Videos.All(x => x is { Id: > 0 } && x.GameId == game.Id &&
            AniListPlayback.ValidTrailer(new("youtube", x.VideoId)) && MediaFields.Text(x.Name, 500, false) &&
            MediaFields.OptionalText(x.OriginalName, 500));

    public static bool Valid(IgdbResult? result) => result is { Games.Length: <= 20 } && result.FetchedAtUtc != default
        && result.Games.All(Valid) && result.Games.Select(x => x.Id).Distinct().Count() == result.Games.Length;

    public static string Key(GameVideoQuery query) => "igdb-v2:" + Sha256Hex.Json(query);

    public static string IdentityFormat(IgdbGame game) => game.Kind + (game.ParentGame is { } id
        ? "; parent_game=" + id
        : "");

    // A presentation shortlist, never an identity decision. Keep the complete
    // result available for manual review, including unknown platform/type data.
    public static (IgdbGame[] Primary, IgdbGame[] Other) GroupCandidates(GameVideoSource source, IgdbGame[] games,
        MediaIdentityDecisionDocument? decisions)
    {
        if (games.Length == 0) return ([], []);
        var names = source.Aliases.Prepend(source.Title).Select(TitleKey).ToHashSet(StringComparer.Ordinal);
        names.Remove("");
        var developers = source.Developers.Select(TitleKey).ToHashSet(StringComparer.Ordinal);
        var primary = new List<IgdbGame>();
        var other = new List<IgdbGame>();
        foreach (var game in games)
        {
            var pc = source.CatalogWork ||
                game.Platforms.Any(x => x.Equals("PC (Microsoft Windows)", StringComparison.OrdinalIgnoreCase)
                || x.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
                x is "PC-98" or "PC-8800 Series" or "DOS");
            bool relevant = pc && decisions?.Rejects(new("IGDB", "Game", game.Id.ToString())) != true
                && (SteamMatches(source, game) || game.Kind is "Main Game" or "Remake" or "Remaster" or "Expanded Game"
                    && (names.Contains(TitleKey(game.Name)) ||
                        game.Aliases.Any(alias => names.Contains(TitleKey(alias)))));
            (relevant ? primary : other).Add(game);
        }
        int Order(IgdbGame game) => SteamMatches(source, game) ? 0
            : source.ReleaseDate is { Length: > 0 } date && game.ReleaseDate == date ? 1
            : game.Developers.Any(d => developers.Contains(TitleKey(d))) ? 2 : 3;
        return (primary.OrderBy(Order).ThenBy(x => x.ReleaseDate ?? "9999")
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Id).ToArray(),
            other.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Id).ToArray());
    }

    public static string CandidateKind(IgdbGame game) => game.Kind switch
    {
        "Main Game" => "游戏本篇",
        "Remake" => "重制版",
        "Remaster" => "高清重制版",
        "Port" => "移植版",
        "Bundle" => "合集",
        "Mod" => "Mod",
        "Expanded Game" => "扩展版",
        "Standalone Expansion" => "独立扩展",
        "Episode" => "分章作品",
        "Expansion" => "扩展内容",
        "DLC Add-on" => "追加内容",
        _ => game.Kind
    };

    public static bool SteamMatches(GameVideoSource source, IgdbGame game) => source.SteamId is { } steam
        && game.ExternalIds.Any(x => x.Source.Equals("Steam", StringComparison.OrdinalIgnoreCase) && x.Id == steam);

    public static bool InstalledEditionMatches(GameVideoSource source, IgdbGame game) =>
        source.InstallationSteamId is { } installed
        && installed == source.SteamId && SteamMatches(source, game)
        && game.Kind is "Main Game" or "Remake" or "Remaster" or "Port" or "Expanded Game"
        && game.Platforms.Any(x => x.Equals("PC (Microsoft Windows)", StringComparison.OrdinalIgnoreCase) ||
            x.Equals("Windows", StringComparison.OrdinalIgnoreCase));

    private static string TitleKey(string value)
    {
        try
        {
            var key = new StringBuilder(value.Length);
            foreach (var rune in value.Normalize(NormalizationForm.FormKC).EnumerateRunes())
            {
                if (!Rune.IsLetterOrDigit(rune)) continue;
                var lower = Rune.ToLowerInvariant(rune);
                if (lower.IsBmp)
                    key.Append((char)lower.Value);
                else key.Append(lower.ToString());
            }
            return key.ToString();
        }
        catch (ArgumentException)
        {
            return "";
        }
    }

    public static string Classification(string name)
    {
        var text = name.ToLowerInvariant();
        if (text.Contains("trailer") || text.Contains("ティザー") || text.Contains("プロモーション"))
            return "宣传片 · 按视频名称";
        if (text.Contains("opening") || text.Contains("オープニング") || text == "op" || text.StartsWith("op "))
            return "OP · 按视频名称";
        if (text.Contains("gameplay") || text.Contains("プレイ動画")) return "实机影像 · 按视频名称";
        return "宣传影像";
    }

    public static bool TryYouTube(string? input, out string id)
    {
        id = "";
        if (input is not { Length: > 0 and <= 2048 } || !Uri.TryCreate(input, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length > 0)
            return false;
        var host = uri.IdnHost.ToLowerInvariant();
        if (host == "youtu.be")
            id = uri.AbsolutePath.Trim('/');
        else if (host is "youtube.com" or "www.youtube.com" or "m.youtube.com" && uri.AbsolutePath == "/watch")
        {
            var ids = uri.Query.TrimStart('?').Split('&').Where(x => x.StartsWith("v=", StringComparison.Ordinal))
                .Select(x => x[2..]).ToArray();
            if (ids.Length == 1) id = ids[0];
        }
        return AniListPlayback.ValidTrailer(new("youtube", id));
    }
}

public sealed class GameVideoReader(IGameVideoProvider provider, IGameVideoCache? cache = null,
    Func<DateTimeOffset>? clock = null)
{
    // Only a reviewed identity, an unambiguous provider ID or one proved installation
    // can select a game. Title/alias search only contributes candidates.
    public async Task<(IgdbResult Result, IgdbGame? Match, bool Installed, bool Stale)> FindAsync(
        GameVideoSource source, MediaIdentityDecisionDocument choices, string? search, bool refresh,
        CancellationToken token)
    {
        var choice = choices.Confirmed;
        int? id = choice is not null ? int.Parse(choice.Target.Id)
            : source.InstallationSteamId is null && source.ExplicitIds.Length == 1 ? source.ExplicitIds[0] : null;
        var query = new GameVideoQuery(search ?? source.Title, search is null ? source.SteamId : null,
            search is null ? id : null);
        var (data, stale) = await QueryAsync(query, refresh, token).ConfigureAwait(false);
        // A missing Steam mapping may still have a title entry. Try at most
        // three bounded queries; never fall back from a confirmed/exact ID.
        if (search is null && id is null)
        {
            var alternatives = (source.SteamId is null ? source.Aliases : new[] { source.Title }.Concat(source.Aliases))
                .Where(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 200
                    && (source.SteamId is not null || x != source.Title))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2);
            foreach (var title in alternatives)
            {
                token.ThrowIfCancellationRequested();
                if (source.SteamId is not null && data.Games.Length > 0) break;
                try
                {
                    var (extra, extraStale) = await QueryAsync(new(title), refresh, token).ConfigureAwait(false);
                    var merged = extra.Games.Concat(data.Games).DistinctBy(x => x.Id).ToArray();
                    data = new(merged.Take(20).ToArray(), data.Complete && extra.Complete && merged.Length <= 20,
                        extra.FetchedAtUtc > data.FetchedAtUtc ? extra.FetchedAtUtc : data.FetchedAtUtc);
                    stale |= extraStale;
                }
                catch (IOException) when (data.Games.Length > 0)
                {
                    data = data with { Complete = false };
                }
            }
        }

        IgdbGame? match = null;
        if (search is null && data.Complete)
        {
            if (id is { } expected)
                match = data.Games.SingleOrDefault(g => g.Id == expected);
            else if (!stale && source.InstallationSteamId is not null)
            {
                var editions = data.Games.Where(g => GameVideos.InstalledEditionMatches(source, g)).Take(2).ToArray();
                if (editions.Length == 1) match = editions[0];
            }
        }
        if (match is not null)
        {
            // A withdrawal, like an exclusion, prevents automatic reattachment.
            if (choice is null ? choices.Decisions.Any(d => d.Target.Id == match.Id.ToString())
                : MediaIdentityDecisionRules.NeedsReview(source.Context, choice)
                    || choice.TargetFormat != GameVideos.IdentityFormat(match) ||
                    choice.TargetParentId != match.VersionParent?.ToString())
                match = null;
        }
        return (data, match, match is not null && id is null, stale);
    }

    public async Task<(IgdbResult Result,
        bool Stale)> QueryAsync(GameVideoQuery query, bool refresh, CancellationToken cancellation)
    {
        var now = clock?.Invoke() ?? DateTimeOffset.UtcNow;
        var key = GameVideos.Key(query);
        var prior = cache is null ? null : await cache.ReadAsync(key, cancellation);
        // Positive legacy rows remain available offline. Old empty rows may have
        // discarded unnamed IGDB videos and must never suppress a fresh query.
        if (prior is null && cache is not null)
        {
            var legacy = await cache.ReadAsync(key.Replace("igdb-v2:", "igdb-v1:", StringComparison.Ordinal),
                cancellation);
            if (legacy?.Games?.Any(g => g?.Videos?.Length > 0) == true) prior = legacy;
        }
        if (prior is not null && (!GameVideos.Valid(prior) || query.Id is { } expected
            && (prior.Games.Length > 1 || prior.Games.Any(x => x.Id != expected))
            || now - prior.FetchedAtUtc < TimeSpan.Zero || now - prior.FetchedAtUtc > TimeSpan.FromDays(7)))
            prior = null;
        if (!refresh && prior is not null && now - prior.FetchedAtUtc < (prior.Games.Any(g => g.Videos.Length > 0)
            ? TimeSpan.FromHours(12)
            : TimeSpan.FromMinutes(30)))
            return (prior, false);
        try
        {
            var value = await provider.QueryAsync(query, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!GameVideos.Valid(value) || query.Id is { } id
                && (value.Games.Length > 1 || value.Games.Any(x => x.Id != id)))
                throw new GameVideoException("invalid_response");
            if (cache is not null)
                try
                {
                    await cache.WriteAsync(key, value, cancellation);
                }
                catch (IOException) { }
            return (value, false);
        }
        catch (IOException) when (prior is not null)
        {
            cancellation.ThrowIfCancellationRequested();
            return (prior, true);
        }
    }
}
