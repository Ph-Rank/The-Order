using System.Text.Json;
using System.Text.RegularExpressions;
using static TheOrder.Application.Playground.PlaygroundText;

namespace TheOrder.Application.Playground;

public static class PlaygroundWork
{
    private const string LibraryKeyPrefix = "Native:LibraryEntry:";

    public static string WorkKeyFor(LibraryEntry entry)
    {
        var metadata = entry.Metadata;
        if (metadata is null)
            return LibraryKeyPrefix + Uri.EscapeDataString(entry.Id) + "|Unlinked";
        var references = metadata.References.Select(r => new
        {
            source = r.Source.Trim().ToLowerInvariant(),
            r.Id,
            resource = Uri.TryCreate(r.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
                ? uri.IdnHost.ToLowerInvariant() + uri.AbsolutePath.TrimEnd('/') : "unknown"
        })
            .OrderBy(r => r.source, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal)
            .ThenBy(r => r.resource, StringComparer.Ordinal).ToArray();
        // WorkMetadata can carry mixed-source/imported IDs. Preserve its real
        // namespace evidence; never invent a NextMoe or media interpretation.
        return LibraryKeyPrefix + Uri.EscapeDataString(entry.Id) + "|Metadata:" + Uri.EscapeDataString(metadata.Id)
            + "|Evidence:" + Hash(JsonSerializer.SerializeToUtf8Bytes(references))[7..31];
    }

    internal static LibraryEntry? FindWork(LibrarySnapshot? snapshot, string key)
    {
        if (snapshot is null || !key.StartsWith(LibraryKeyPrefix, StringComparison.Ordinal))
            return null;
        int separator = key.IndexOf('|', LibraryKeyPrefix.Length);
        if (separator < 0) return null;
        // The ID narrows the lookup. Hash the current evidence before admitting any record.
        var id = Uri.UnescapeDataString(key[LibraryKeyPrefix.Length..separator]);
        // Escaping historical UTF-16 identifiers replaces isolated surrogates with U+FFFD.
        // Such keys can name multiple entries. Keep the original first complete evidence match.
        if (id.Contains('\uFFFD'))
            return snapshot.Entries.FirstOrDefault(entry => WorkKeyFor(entry) == key);
        return snapshot.Find(id) is { } entry && WorkKeyFor(entry) == key ? entry : null;
    }

    internal static string GameOverlayKeyFor(LibraryEntry entry) =>
        $"game:{entry.Id}:{Hash(WorkKeyFor(entry))["sha256:".Length..]}";

    internal static string? MentionedWork(PlaygroundTurn turn, string text)
    {
        if (!turn.Permissions.Library) return null;
        var matches = MentionedEntries(turn.ReadLibrary(), text).Take(2).ToArray();
        return matches.Length == 1 ? WorkKeyFor(matches[0]) : null;
    }

    internal static IEnumerable<string> Aliases(LibraryEntry e) => new[]
    {
        e.Name,
        e.Metadata?.Title ?? "",
        e.Metadata?.OriginalTitle ?? ""
    }
        .Concat(e.Metadata?.Aliases ?? []).Where(x => !string.IsNullOrWhiteSpace(x));

    internal static IEnumerable<LibraryEntry> MentionedEntries(LibrarySnapshot? library, string text)
    {
        var mentions = Mentions(text);
        return library?.Entries.Where(e => Aliases(e).Any(mentions)) ?? [];
    }

    internal static string AliasPattern(string alias) => System.Text.Ascii.IsValid(alias)
        ? @"(?<![A-Za-z0-9])" + Regex.Escape(alias) + @"(?![A-Za-z0-9])" : Regex.Escape(alias);

    internal static Func<string, bool> Mentions(string text)
    {
        string? normalized = null;
        // IgnoreCase follows the current culture. Only skip building a pattern when
        // an ASCII alias cannot match, including via dotted I or the Kelvin sign.
        bool specialCase = Regex.IsMatch(text, @"(?=[^\x00-\x7F])(?i:[a-zA-Z])");
        return alias => alias.Length >= 2 && (System.Text.Ascii.IsValid(alias)
            ? (specialCase || text.Contains(alias, StringComparison.OrdinalIgnoreCase))
                && Regex.IsMatch(text, AliasPattern(alias), RegexOptions.IgnoreCase)
            : (normalized ??= Normalize(text)).Contains(Normalize(alias), StringComparison.Ordinal));
    }
}
