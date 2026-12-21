using System.Text;
using System.Text.RegularExpressions;
using TheOrder.Application.Migrations;

namespace TheOrder.Infrastructure.Migration;

internal static class VniteArchive
{
    private const string Doc = "ÿdocument-storeÿ", Seq = "ÿby-sequenceÿ", Meta = "ÿmeta-storeÿ";

    internal static ImportDataset Read(InterchangeArchive archive, string digest, CancellationToken cancellation)
    {
        using var temp = new InterchangeTemp();
        var games = ReadDatabase(archive, "game", temp.Root, cancellation);
        var locals = archive.Has("game-local/CURRENT")
            ? ReadDatabase(archive, "game-local", temp.Root, cancellation)
            : [];
        var collections = archive.Has("game-collection/CURRENT")
            ? ReadDatabase(archive, "game-collection", temp.Root, cancellation)
            : [];
        var categories = IndexCollections(games.Keys, collections.Values, cancellation);
        return ImportRecord.Dataset("vnite", digest, games.Values, document =>
        {
            var id = document.At("_id").Str(200);
            if (id.Length == 0 || !categories.TryGetValue(id, out var labels))
                throw new InvalidDataException("VNITE_GAME_LAYOUT_UNSUPPORTED");
            var game = ReadMetadata(id, document.At("metadata"));
            game.Categories = labels;
            ReadHistory(game, document.At("record"));
            if (locals.TryGetValue(id, out var local)) ReadInstallation(game, local);
            var notes = document.At("memory").At("memoryList");
            if (notes.ValueKind == JsonValueKind.Object)
                game.Notes = string.Join("\n\n", notes.EnumerateObject()
                    .Select(n => n.Value.At("note").Str(20000)).Where(n => n.Length > 0));
            return game.Finish();
        }, cancellation);
    }

    private static ImportRecord ReadMetadata(string id, JsonElement metadata)
    {
        if (metadata.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("VNITE_GAME_LAYOUT_UNSUPPORTED");
        var game = new ImportRecord("vnite", id, metadata.At("name").Str())
        {
            Original = metadata.At("originalName").Str()
        };
        game.Identity("vndb", metadata.At("vndbId").Str(200));
        game.Identity("steam", metadata.At("steamId").Str(200));
        foreach (var link in metadata.At("relatedSites").Items())
            game.IdentityFromLink(link.At("url").Str(2048));
        var tags = metadata.At("tags").Items().Concat(metadata.At("genres").Items());
        game.Tags.AddRange(tags.Select(t => t.Str(200)));
        return game;
    }

    private static void ReadHistory(ImportRecord game, JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("VNITE_GAME_LAYOUT_UNSUPPORTED");
        game.Total = Milliseconds(record.At("playTime"));
        game.Status = record.At("playStatus").Str() switch
        {
            "finished" or "multiple" => "completed",
            "playing" or "partial" => "playing",
            "shelved" => "paused",
            "unplayed" or "" => "planned",
            _ => throw new InvalidDataException("UNKNOWN_PROGRESS")
        };
        var score = record.At("score");
        if (score.ValueKind == JsonValueKind.Number && score.GetDouble() >= 0) game.Rating = score.GetDouble();
        var added = record.At("addDate").Str(100);
        var last = record.At("lastRunDate").Str(100);
        game.Added = ImportRecord.Timestamp(added);
        game.Last = ImportRecord.Timestamp(last);
        game.AddedLocal = game.Added is null ? added : null;
        game.LastLocal = game.Last is null ? last : null;
        foreach (var timer in record.At("timers").Items())
            game.Session("timer-" + game.Sessions.Count, ImportRecord.Timestamp(timer.At("start").Str(100)),
                ImportRecord.Timestamp(timer.At("end").Str(100)));
        foreach (var day in record.At("dailyPlayTimes").Items())
        {
            var seconds = Milliseconds(day.At("playTime"));
            if (!DateOnly.TryParseExact(day.At("date").Str(100), "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None,
                out var date) || seconds > 86400)
                throw new InvalidDataException("INVALID_DAILY_TIME");
            if (seconds > 0) game.Days.Add(new(date, seconds));
        }
    }

    private static void ReadInstallation(ImportRecord game, JsonElement local)
    {
        var launcher = local.At("launcher");
        var mode = launcher.At("mode").Str();
        var file = launcher.At("fileConfig");
        game.Installation(local.At("path").At("gamePath").Str(2048), file.At("path").Str(2048), mode);
        if (mode is "script" or "url" || file.At("args").Items().Any())
            game.Issue("launch", "CUSTOM_LAUNCH_CONFIGURATION_NOT_IMPORTED");
    }

    // An empty label list means no memberships. A missing key means membership could not
    // be determined and the record must be rejected, just like a malformed game.
    internal static Dictionary<string, List<string>> IndexCollections(IEnumerable<string> gameIds,
        IEnumerable<JsonElement> collections, CancellationToken token)
    {
        var result = gameIds.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var collection in collections)
        {
            token.ThrowIfCancellationRequested();
            var members = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var id in collection.At("games").Items()) members.Add(id.Str(200));
            }
            catch (InvalidDataException)
            {
                // Only IDs seen before the bad value have a definite answer for this collection.
                foreach (var id in result.Keys.Except(members).ToArray()) result.Remove(id);
            }

            string label;
            try
            {
                label = collection.At("name").Str(200);
            }
            catch (InvalidDataException)
            {
                foreach (var id in members) result.Remove(id);
                continue;
            }
            foreach (var id in members)
                if (result.TryGetValue(id, out var labels) && labels.Count < ImportValidation.MaximumLabels &&
                    !labels.Contains(label))
                    labels.Add(label);
        }
        return result;
    }

    private static long Milliseconds(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? 0
        : value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n) &&
            n >= 0 && n <= 1_000_000_000_000_000
            ? checked((long)Math.Floor(n / 1000))
            : throw new InvalidDataException("INVALID_MILLISECONDS");

    private static string ExtractDatabase(InterchangeArchive archive, string name, string temp, CancellationToken token)
    {
        var current = archive.Text(name + "/CURRENT", token);
        if (!Regex.IsMatch(current, "^MANIFEST-[0-9]{1,12}\\n$", RegexOptions.CultureInvariant) ||
            !archive.Has(name + "/" + current.Trim()))
            throw new InvalidDataException("UNSAFE_OR_INCOMPLETE_LEVELDB_MANIFEST");
        var folder = Path.Combine(temp, name);
        Directory.CreateDirectory(folder);
        long bytes = 0;
        foreach (var member in archive.Entries.Keys
            .Where(n => n.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)))
        {
            token.ThrowIfCancellationRequested();
            var file = member[(name.Length + 1)..];
            if (!Regex.IsMatch(file, @"^(CURRENT|MANIFEST-[0-9]{1,12}|[0-9]{1,12}\.(ldb|sst|log))$",
                RegexOptions.CultureInvariant))
                continue;
            if (archive.Entries[member].Length > 128L * 1024 * 1024 - bytes)
            {
                // Preserve member-corruption errors before rejecting the aggregate, without growing the temp DB.
                archive.CopyMember(member, Stream.Null, 64 * 1024 * 1024, token);
                throw new InvalidDataException("LEVELDB_SNAPSHOT_LIMIT");
            }
            using var output = new FileStream(Path.Combine(folder, file), FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            bytes += archive.CopyMember(member, output, 64 * 1024 * 1024, token);
        }
        return folder;
    }

    private static Dictionary<string, JsonElement> ReadDatabase(InterchangeArchive archive, string name,
        string temp, CancellationToken token)
    {
        var folder = ExtractDatabase(archive, name, temp, token);
        using var options = new LevelDB.Options
        {
            CreateIfMissing = false,
            ParanoidChecks = true,
            MaxOpenFiles = 32,
            WriteBufferSize = 1024 * 1024
        };
        using var db = new LevelDB.DB(options, folder);
        using var read = new LevelDB.ReadOptions { VerifyCheckSums = true, FillCache = false };
        using var iterator = db.CreateIterator(read);
        iterator.Seek(Doc);
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var active = 0;
        while (iterator.IsValid())
        {
            token.ThrowIfCancellationRequested();
            var key = iterator.KeyAsString();
            if (!key.StartsWith(Doc, StringComparison.Ordinal)) break;
            var data = iterator.Value();
            if (data.Length > 1024 * 1024) throw new InvalidDataException("LEVELDB_DOCUMENT_LIMIT");
            var metadata = ImportJson.Parse(data);
            var id = metadata.At("id").Str(200);
            var rev = metadata.At("winningRev").Str(200);
            if (rev.Length == 0) rev = metadata.At("rev").Str(200);
            if (metadata.At("deleted").ValueKind != JsonValueKind.True)
            {
                active++;
                var seq = metadata.At("rev_map").At(rev).Int();
                if (seq == 0) throw new InvalidDataException("LEVELDB_WINNING_REVISION_MISSING");
                var body = db.Get(Seq + seq.ToString("D16", System.Globalization.CultureInfo.InvariantCulture));
                if (body is null || Encoding.UTF8.GetByteCount(body) > 1024 * 1024)
                    throw new InvalidDataException("LEVELDB_DOCUMENT_MISSING");
                var json = ImportJson.Parse(body);
                if (json.At("_id").Str(200) != id || json.At("_rev").Str(200) != rev ||
                    !id.StartsWith('_') && !result.TryAdd(id, json))
                    throw new InvalidDataException("LEVELDB_REVISION_BINDING_INVALID");
                if (result.Count > 10000) throw new InvalidDataException("SOURCE_GAME_LIMIT");
            }
            iterator.Next();
        }
        if (!int.TryParse(db.Get(Meta + "_local_doc_count"), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var expected)
            || expected != active)
            throw new InvalidDataException("LEVELDB_DOCUMENT_COUNT_MISMATCH");
        return result;
    }

    internal static void WriteDatabase(string folder, IEnumerable<object> documents)
    {
        using var options = new LevelDB.Options { CreateIfMissing = true, ErrorIfExists = true, ParanoidChecks = true };
        using var db = new LevelDB.DB(options, folder);
        var seq = 0;
        foreach (var value in documents)
        {
            var doc = JsonSerializer.SerializeToNode(value)!.AsObject();
            var id = doc["_id"]!.GetValue<string>();
            var hash = ImportHash.Of(value)[..32];
            var rev = "1-" + hash;
            doc["_rev"] = rev;
            seq++;
            db.Put(Seq + seq.ToString("D16", System.Globalization.CultureInfo.InvariantCulture), doc.ToJsonString());
            db.Put(Doc + id, JsonSerializer.Serialize(new
            {
                id,
                rev,
                winningRev = rev,
                deleted = false,
                seq,
                rev_map = new Dictionary<string, int> { [rev] = seq },
                rev_tree = new[]
                {
                    new { pos = 1, ids = new object[] { hash, new { status = "available" }, Array.Empty<object>() } }
                }
            }));
        }
        db.Put(Meta + "_local_doc_count", seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
        db.Put(Meta + "_local_last_update_seq", seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
        db.Put(Meta + "_local_uuid", JsonSerializer.Serialize(Guid.NewGuid().ToString("D")));
    }
}
