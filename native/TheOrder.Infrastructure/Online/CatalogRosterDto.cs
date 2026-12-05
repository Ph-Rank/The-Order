using System.Text;
using System.Text.Json;
using TheOrder.Infrastructure.Recognition;
using static TheOrder.Infrastructure.Online.RemoteWorkDto;

namespace TheOrder.Infrastructure.Online;

// Display-only consolidation of duplicate catalog roster entries. No canonical
// ids, local identity facts, recognition evidence or library data are inferred.
internal static class CatalogRosterDto
{
    internal static string? VoiceIdentity(JsonElement voice) => ValidId(Text(voice, "person_id")) ? "person:" + Text(voice, "person_id") : ValidId(Text(voice, "id")) ? "credit:" + Text(voice, "id") : null;
    private static string Clean(string name) => string.Concat(name.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
    private static HashSet<string> Spellings(JsonElement row)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in CatalogDisplayDto.Names(row).Where(n => !n.IsMachine).Select(n => n.Value).Append(Text(row, "display_name")).Where(n => n.Length is > 0 and <= 500))
        {
            // Orthographic variants only, not fuzzy names, invented readings or aliases.
            foreach (var spelling in LocalQueryVariants.Chinese(name).Prepend(name))
                if (Clean(spelling) is {Length:>0} key && !key.All(c => c == '?')) result.Add(key);
        }
        return result;
    }
    private sealed record Row(JsonElement Value, HashSet<string> Names, JsonElement[] Voices)
    {
        public bool Supplement => Image(Field(Value, "image")) is null && Text(Value, "roster_role") is "" or "unknown" && Text(Value, "identity").Length == 0;
        public bool IllustratedRoster => Image(Field(Value, "image")) is not null && Text(Value, "roster_role") is "main" or "secondary" or "appears";
    }
    private static bool SameVoiceIdentity(JsonElement a, JsonElement b)
    {
        var personA = Text(a, "person_id"); var personB = Text(b, "person_id");
        if (ValidId(personA) && ValidId(personB) && personA != personB) return false;
        // A name is not proof that two separately numbered credit names describe
        // one actor. Only an exact credit or explicit person identity can bridge
        // partial rows; aliases must not erase a different known identifier.
        var creditA = Text(a, "id"); var creditB = Text(b, "id");
        return ValidId(creditA) && creditA == creditB
            || ValidId(personA) && personA == personB;
    }
    internal static IEnumerable<JsonElement[]> Groups(JsonElement work)
    {
        var rows = Rows(work, "characters").Take(500).Where(c => ValidId(Text(c, "id"))).Select(c => new Row(c, Spellings(c), Rows(c, "voices").Take(16).ToArray()));
        // GroupBy retains first-seen character and credit order. Evidence always
        // comes from the original IDs, never from a supplement attached later.
        var groups = rows.GroupBy(row => Text(row.Value, "id")).Select(g => g.ToArray()).ToArray();
        var anchors = groups.Where(g => g.Any(r => r.IllustratedRoster)).ToArray();
        var attachments = new Dictionary<Row[], Row[]>();
        foreach (var supplement in groups.Where(g => g.All(r => r.Supplement)))
        {
            var precise = anchors.Where(anchor => anchor.Any(row => supplement.Any(extra =>
                extra.Names.Overlaps(row.Names) && extra.Voices.Any(v => VoiceIdentity(v) is { } id
                    && anchor.Any(member => member.Voices.Any(w => VoiceIdentity(w) == id))))));
            var compatible = anchors.Where(anchor => anchor.Any(row => row.IllustratedRoster && supplement.Any(extra =>
                extra.Names.Overlaps(row.Names) && extra.Voices.Any(v => row.Voices.Any(w => SameVoiceIdentity(v, w))))));
            var matches = precise.Take(2).ToArray();
            if (matches.Length == 0) matches = compatible.Take(2).ToArray();
            if (matches.Length == 1) attachments.Add(supplement, matches[0]);
        }
        var children = groups.Where(attachments.ContainsKey).ToLookup(group => attachments[group]);
        return groups.Where(group => !attachments.ContainsKey(group))
            .Select(group => group.Concat(children[group].SelectMany(extra => extra)).Select(row => row.Value).ToArray())
            .ToArray();
    }
    internal static IEnumerable<JsonElement> Voices(IEnumerable<JsonElement> rows)
    {
        var kept = new List<JsonElement>();
        foreach (var voice in rows.Where(v => Localized(v).Length > 0))
        {
            var identity = VoiceIdentity(voice);
            if (kept.Any(other => SameVoiceIdentity(voice, other) || identity is null && VoiceIdentity(other) is null && Clean(Localized(voice)) == Clean(Localized(other)))) continue;
            kept.Add(voice); if (kept.Count == 16) break;
        }
        return kept;
    }
}
