using TheOrder.Domain;
using System.Text;
using TheOrder.Infrastructure.Recognition;
using static TheOrder.Infrastructure.Online.NextMoeJson;
using static TheOrder.Infrastructure.Online.CatalogJson;

namespace TheOrder.Infrastructure.Online;

// Display-only consolidation of duplicate catalog roster entries. No canonical
// ids, local identity facts, recognition evidence or library data are inferred.
internal static class CatalogRosterDto
{
    private static string Clean(string name) =>
        string.Concat(name.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();

    private static HashSet<string> Spellings(JsonElement row)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in NextMoeJson.Names(row).Where(n => !n.IsMachine).Select(n => n.Value)
            .Append(Text(row, "display_name")).Where(n => n.Length is > 0 and <= 500))
        {
            // Orthographic variants only, not fuzzy names, invented readings or aliases.
            foreach (var spelling in LocalQueryVariants.Chinese(name).Prepend(name))
                if (Clean(spelling) is { Length: > 0 } key && !key.All(c => c == '?')) result.Add(key);
        }
        return result;
    }

    // Person IDs take precedence over credits. A matching credit can bridge a
    // missing person ID, never two different known people.
    private readonly record struct Voice(string? Person, string? Credit)
    {
        private static string? Id(string value) => CatalogIds.IsNextMoe(value) ? value : null;

        public static Voice Read(JsonElement row) => new(Id(Text(row, "person_id")), Id(Text(row, "id")));

        public Voice Primary => Person is null ? this : new(Person, null);

        public bool Matches(Voice other) => Person is not null && other.Person is not null
            ? Person == other.Person : Credit is not null && Credit == other.Credit;
    }

    private sealed class Row(JsonElement value)
    {
        public JsonElement Value => value;
        public bool Supplement => !Illustrated && Text(value, "roster_role") is "" or "unknown" &&
            Text(value, "identity").Length == 0;
        public bool Anchor => Illustrated && Text(value, "roster_role") is "main" or "secondary" or "appears";
        private bool Illustrated { get; } = Image(Field(value, "image")) is not null;
        public Voice[] Voices => field ??= Rows(value, "voices").Take(16).Select(Voice.Read).ToArray();
        public HashSet<string> Names => field ??= Spellings(value);

        public bool Compatible(Row extra) => extra.Voices.Any(v => Voices.Any(v.Matches)) &&
            Names.Overlaps(extra.Names);
    }

    internal static IEnumerable<JsonElement[]> Groups(JsonElement work)
    {
        // Only original rows may supply evidence. A precise voice and an alias
        // can occur on different rows for one character ID. A partial credit
        // bridge requires both proofs on the same illustrated row.
        var groups = Rows(work, "characters").Take(500).Where(c => CatalogIds.IsNextMoe(Text(c, "id")))
            .GroupBy(c => Text(c, "id"), c => new Row(c)).Select(g => g.ToArray()).ToArray();
        var extras = groups.Where(g => g.All(r => r.Supplement)).ToArray();
        if (extras.Length == 0) return groups.Select(g => g.Select(r => r.Value).ToArray());

        var anchors = groups.Where(g => g.Any(r => r.Anchor)).Select(g => (
            Rows: g, Voices: g.SelectMany(r => r.Voices).Where(v => v != default).Select(v => v.Primary).ToHashSet()
        )).ToArray();
        var attachments = new Dictionary<Row[], Row[]>();
        foreach (var extra in extras)
        {
            var matches = anchors.Where(a => extra.Any(e => e.Voices.Any(v => a.Voices.Contains(v.Primary))
                && a.Rows.Any(r => e.Names.Overlaps(r.Names)))).Take(2).ToArray();
            if (matches.Length == 0)
                matches = anchors.Where(a => a.Rows.Any(r => r.Anchor && extra.Any(r.Compatible))).Take(2).ToArray();
            if (matches.Length == 1) attachments.Add(extra, matches[0].Rows);
        }
        var children = groups.Where(attachments.ContainsKey).ToLookup(group => attachments[group]);
        return groups.Where(group => !attachments.ContainsKey(group))
            .Select(group => group.Concat(children[group].SelectMany(extra => extra)).Select(row => row.Value)
            .ToArray())
            .ToArray();
    }

    internal static IEnumerable<JsonElement> Voices(IEnumerable<JsonElement> rows)
    {
        var kept = new List<Voice>();
        var unnumbered = new HashSet<string>();
        foreach (var row in rows)
        {
            var name = Localized(row);
            if (name.Length == 0) continue;
            var id = Voice.Read(row);
            if (id == default ? !unnumbered.Add(Clean(name)) : kept.Any(id.Matches)) continue;
            yield return row;
            kept.Add(id);
            if (kept.Count == 16) yield break;
        }
    }
}
