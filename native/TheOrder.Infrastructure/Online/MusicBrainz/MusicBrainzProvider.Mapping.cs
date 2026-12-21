using static TheOrder.Infrastructure.Online.CatalogJson;

namespace TheOrder.Infrastructure.Online;

public sealed partial class MusicBrainzProvider
{
    public static MusicBrainzSearchResult MapSearch(JsonElement root, bool browse = false)
    {
        var total = IntField(root, browse ? "release-count" : "count");
        if (total is null or < 0 || !root.TryGetProperty("releases", out var rows) ||
            rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 25)
            throw Invalid();
        var candidates = rows.EnumerateArray().Select(MapCandidate).ToImmutableArray();
        var result = new MusicBrainzSearchResult(candidates, total.Value, total > candidates.Length, null, null);
        if (!MusicBrainzValidation.Search(result)) throw Invalid();
        return result;
    }

    public static MusicBrainzReleaseCandidate MapCandidate(JsonElement root)
    {
        var id = Id(root, "id", required: true)!;
        JsonElement group = default;
        root.TryGetProperty("release-group", out group);
        var labels = OptionalRows(root, "label-info", 64).Select(row =>
        {
            row.TryGetProperty("label", out var label);
            return new MusicBrainzLabel(Text(label, "name", 500), OptionalText(row, "catalog-number", 200));
        }).ToImmutableArray();
        int? discs = null, tracks = IntField(root, "track-count");
        ImmutableArray<string> formats = [];
        if (root.TryGetProperty("media", out var media) && media.ValueKind != JsonValueKind.Null)
        {
            if (media.ValueKind != JsonValueKind.Array || media.GetArrayLength() > 50) throw Invalid();
            discs = media.GetArrayLength();
            tracks = media.EnumerateArray().Sum(x => IntField(x, "track-count") ?? 0);
            formats = media.EnumerateArray().Select(x => OptionalText(x, "format", 100)).OfType<string>()
                .Distinct().ToImmutableArray();
        }
        var date = OptionalText(root, "date", 100);
        if (date is not null && !MusicBrainzValidation.Date(date)) throw Invalid();
        var value = new MusicBrainzReleaseCandidate(id, Id(group, "id"), Text(root, "title", 2000, required: true),
            Artist(root), date,
            OptionalText(root, "country", 100), Text(root, "status", 100), OptionalText(root, "barcode", 100),
            labels, discs, tracks)
        {
            Disambiguation = OptionalText(root, "disambiguation", 1000),
            Packaging = OptionalText(root, "packaging", 100),
            TextLanguage = TextRepresentation(root, "language"),
            TextScript = TextRepresentation(root, "script"),
            MediaFormats = formats,
            ReleaseEvents = ReleaseEvents(root),
            ArtistCredits = ArtistCredits(root)
        };
        if (!MusicBrainzValidation.Candidate(value)) throw Invalid();
        return value;
    }

    public static MusicBrainzAlbum MapAlbum(string releaseId, JsonElement root, DateTimeOffset stamp)
    {
        var candidate = MapCandidate(root);
        if (candidate.Id != releaseId) throw Invalid();
        if (!root.TryGetProperty("media", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw Invalid();
        var discs = new List<MusicBrainzDisc>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!row.TryGetProperty("tracks", out var tracks) || tracks.ValueKind != JsonValueKind.Array ||
                tracks.GetArrayLength() > 1000
                || IntField(row, "track-count") != tracks.GetArrayLength())
                throw Invalid();
            var songs = new List<MusicBrainzTrack>();
            foreach (var track in tracks.EnumerateArray())
            {
                track.TryGetProperty("recording", out var recording);
                var credits = Credits(recording).ToList();
                var works = Works(recording, credits);
                songs.Add(new(IntField(track, "position") ?? 0, Text(track, "number", 100),
                    Text(track, "title", 2000, required: true),
                    Artist(track), IntField(track, "length") ?? IntField(recording, "length"),
                    Id(recording, "id"), credits.Distinct().Take(64).ToImmutableArray())
                { Works = works, ArtistCredits = ArtistCredits(track) });
            }
            discs.Add(new(IntField(row, "position") ?? 0, Text(row, "title", 2000), Text(row, "format", 100),
                songs.OrderBy(x => x.Position).ToImmutableArray()));
        }
        root.TryGetProperty("release-group", out var group);
        var types = ArrayStrings(group, "secondary-types", 16, 100);
        var value = new MusicBrainzAlbum(candidate, OptionalText(group, "title", 2000),
            OptionalText(group, "primary-type", 100),
            types, discs.OrderBy(x => x.Position).ToImmutableArray(), Credits(root).Take(128).ToImmutableArray(),
            null, stamp);
        if (!MusicBrainzValidation.Album(value)) throw Invalid();
        return value;
    }

    private static string? TextRepresentation(JsonElement root, string field)
    {
        if (!root.TryGetProperty("text-representation", out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        return OptionalText(value, field, 20);
    }

    private static ImmutableArray<MusicBrainzReleaseEvent> ReleaseEvents(JsonElement root)
    {
        return OptionalRows(root, "release-events", 256).Select(row =>
        {
            if (row.ValueKind != JsonValueKind.Object) throw Invalid();
            string? country = null;
            if (row.TryGetProperty("area", out var area) && area.ValueKind != JsonValueKind.Null)
            {
                if (area.ValueKind != JsonValueKind.Object) throw Invalid();
                country = ArrayStrings(area, "iso-3166-1-codes", 8, 10).FirstOrDefault();
            }
            return new MusicBrainzReleaseEvent(OptionalText(row, "date", 100), country);
        }).ToImmutableArray();
    }

    private static ImmutableArray<MusicBrainzWork> Works(JsonElement recording,
        List<MusicBrainzCredit> recordingCredits)
    {
        if (recording.ValueKind != JsonValueKind.Object || !recording.TryGetProperty("relations", out var rows))
            return [];
        if (rows.ValueKind != JsonValueKind.Array) throw Invalid();
        var works = new List<MusicBrainzWork>();
        foreach (var row in rows.EnumerateArray().Take(256))
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("work", out var work))
                continue;
            if (work.ValueKind != JsonValueKind.Object) throw Invalid();
            var credits = Credits(work).ToImmutableArray();
            recordingCredits.AddRange(credits);
            // Existing partial relation snapshots can contain credits without an entity identity.
            // Keep those legacy credits, but never invent a Work ID from the Recording ID.
            if (!work.TryGetProperty("id", out _) && !work.TryGetProperty("title", out _)) continue;
            var languages = ArrayStrings(work, "languages", 16, 20);
            if (languages.Length == 0 && OptionalText(work, "language", 20) is { } language)
                languages = [language];
            var value = new MusicBrainzWork(Id(work, "id", required: true)!, Text(work, "title", 2000, required: true),
                OptionalText(work, "type", 100), languages, credits.Distinct().Take(64).ToImmutableArray());
            if (!MusicBrainzValidation.Work(value)) throw Invalid();
            var prior = works.FirstOrDefault(x => x.Id == value.Id);
            if (prior is not null)
            {
                if (prior.Title != value.Title || prior.Type != value.Type ||
                    !prior.Languages.ToHashSet().SetEquals(value.Languages)
                    || !prior.Credits.ToHashSet().SetEquals(value.Credits))
                    throw Invalid();
                continue;
            }
            works.Add(value);
            if (works.Count > 16) throw Invalid();
        }
        return works.ToImmutableArray();
    }

    private static IEnumerable<MusicBrainzCredit> Credits(JsonElement root)
    {
        foreach (var row in Rows(root, "relations").Take(256))
        {
            if (Node(row, "artist") is not { ValueKind: JsonValueKind.Object } artist) continue;
            var role = Text(row, "type", 200);
            var name = Text(artist, "name", 500);
            var id = Id(artist, "id");
            if (role.Length == 0 || name.Length == 0) continue;
            var attributes = ArrayStrings(row, "attributes", 16, 100);
            if (attributes.Length > 0) role = (role + " · " + string.Join(", ", attributes));
            if (role.Length <= 200) yield return new(role, name, id);
        }
    }

    private static ImmutableArray<MusicBrainzArtistCredit> ArtistCredits(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("artist-credit", out var rows))
            return [];
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 64) throw Invalid();
        var credits = new List<MusicBrainzArtistCredit>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) throw Invalid();
            var name = Text(row, "name", 500);
            string? id = null;
            if (row.TryGetProperty("artist", out var artist) && artist.ValueKind != JsonValueKind.Null)
            {
                if (artist.ValueKind != JsonValueKind.Object) throw Invalid();
                if (name.Length == 0) name = Text(artist, "name", 500);
                if (artist.TryGetProperty("id", out var identity) && identity.ValueKind != JsonValueKind.Null)
                {
                    if (identity.ValueKind != JsonValueKind.String ||
                        !MusicBrainzReference.ValidId(identity.GetString()))
                        throw Invalid();
                    id = identity.GetString();
                }
            }
            var join = "";
            if (row.TryGetProperty("joinphrase", out var phrase) && phrase.ValueKind != JsonValueKind.Null)
            {
                if (phrase.ValueKind != JsonValueKind.String || !MediaFields.Line(phrase.GetString(), 100))
                    throw Invalid();
                join = phrase.GetString()!; // Spaces are meaningful in credited joins.
            }
            if (name.Length == 0)
            {
                if (id is not null) throw Invalid();
                continue;
            }
            credits.Add(new(name, id, join));
        }
        return credits.ToImmutableArray();
    }

    private static string Artist(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("artist-credit", out var rows))
            return "";
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 64) throw Invalid();
        var result = string.Concat(rows.EnumerateArray().Select(x =>
        {
            var name = Text(x, "name", 500);
            if (name.Length == 0 && x.ValueKind == JsonValueKind.Object && x.TryGetProperty("artist", out var artist))
                name = Text(artist, "name", 500);
            return name + Text(x, "joinphrase", 100);
        }));
        if (!MediaFields.Line(result, 2000)) throw Invalid();
        return result;
    }

    private static IEnumerable<JsonElement> OptionalRows(JsonElement root, string key, int count)
    {
        var rows = Field(root, key);
        if (rows.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return [];
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > count) throw Invalid();
        return rows.EnumerateArray();
    }

    private static string? Id(JsonElement root, string key, bool required = false)
    {
        var value = OptionalText(root, key, 100);
        if (value is null && !required) return null;
        if (!MusicBrainzReference.ValidId(value)) throw Invalid();
        return value;
    }

    private static string Text(JsonElement root, string key, int max, bool required = false)
    {
        var value = OptionalText(root, key, max);
        if (required && string.IsNullOrWhiteSpace(value)) throw Invalid();
        return value ?? "";
    }

    private static string? OptionalText(JsonElement root, string key, int max)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out var value) ||
            value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String || !MediaFields.Line(value.GetString(), max))
            throw Invalid();
        return string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim();
    }

    private static ImmutableArray<string> ArrayStrings(JsonElement root, string key, int count, int max)
    {
        return OptionalRows(root, key, count).Select(x => x.ValueKind == JsonValueKind.String &&
            MediaFields.Line(x.GetString(), max, false)
            ? x.GetString()!
            : throw Invalid()).ToImmutableArray();
    }
}
