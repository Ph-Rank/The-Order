using System.Globalization;
using Microsoft.Data.Sqlite;
using TheOrder.Application.Migrations;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Migration;

internal static class ReinaArchive
{
    // ReinaManager's numeric "clear" field, shared by backup import and export.
    internal static readonly ImmutableArray<string> ClearStates =
        [GameProgress.Default, "wish", "playing", "completed", "paused", "dropped"];

    internal static ImportDataset Read(InterchangeArchive archive, string member, string digest,
        CancellationToken token)
    {
        if (archive.Has(member + "-wal") || archive.Has(member + "-shm") || HasPendingJournal(archive, member))
            throw new InvalidDataException("SQLITE_LIVE_COPY_IS_NOT_A_CONSISTENT_BACKUP");
        using var temp = new InterchangeTemp();
        var path = temp.Extract(archive, member, "snapshot.db", token);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        try
        {
            db.Open();
            using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
            SQLitePCL.raw.sqlite3_limit(db.Handle, SQLitePCL.raw.SQLITE_LIMIT_LENGTH, 1024 * 1024);
            SQLitePCL.raw.sqlite3_limit(db.Handle, SQLitePCL.raw.SQLITE_LIMIT_COLUMN, 200);
            SQLitePCL.raw.sqlite3_limit(db.Handle, SQLitePCL.raw.SQLITE_LIMIT_ATTACHED, 0);
            using (var settings = db.CreateCommand())
            {
                settings.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON; PRAGMA busy_timeout=1000;";
                settings.ExecuteNonQuery();
            }
            return ReadGames(db, digest, token);
        }
        catch (SqliteException e)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidDataException("REINA_DATABASE_INVALID", e);
        }
    }

    private static ImportDataset ReadGames(SqliteConnection db, string digest, CancellationToken token)
    {
        var tables = Tables(db);
        if (!tables.Contains("games") || !tables.Contains("game_statistics"))
            throw new InvalidDataException("REINA_BACKUP_LAYOUT_UNSUPPORTED");
        var games = ReadTable(db, "games", token);
        var sources = tables.Contains("game_sources")
            ? ReadTable(db, "game_sources", token).ToLookup(s => s.At("game_id").Str())
            : null;
        var stats = ReadTable(db, "game_statistics", token).ToDictionary(s => s.At("game_id").Str());
        var sessions = tables.Contains("game_sessions")
            ? ReadTable(db, "game_sessions", token).ToLookup(s => s.At("game_id").Str())
            : null;
        var collections = tables.Contains("collections")
            ? ReadTable(db, "collections", token).ToDictionary(s => s.At("id").Str(), s => s.At("name").Str(200))
            : [];
        var links = tables.Contains("game_collection_link")
            ? ReadTable(db, "game_collection_link", token).ToLookup(s => s.At("game_id").Str())
            : null;
        return ImportRecord.Dataset("reinamanager", digest, games, row =>
        {
            var id = row.At("id").Str(200);
            var game = ReadGame(row, id, sources?[id]);
            if (stats.TryGetValue(id, out var totals))
                ReadHistory(game, totals, sessions?[id] ?? []);
            game.Added = Epoch(row.At("created_at"));
            foreach (var link in links?[id] ?? [])
                if (collections.TryGetValue(link.At("collection_id").Str(), out var category))
                    game.Categories.Add(category);
            return game.Finish();
        }, token);
    }

    private static ImportRecord ReadGame(JsonElement row, string id, IEnumerable<JsonElement>? sources)
    {
        var custom = Object(row.At("custom_data"));
        var facts = Sources(row, sources).ToArray();
        var name = custom.At("name").Str();
        if (name.Length == 0) name = row.At("custom_name").Str();
        if (name.Length == 0)
            name = facts.Select(f => First(f.Data, "name_cn", "name", "title")).FirstOrDefault(n => n.Length > 0) ?? "";

        var game = new ImportRecord("reinamanager", id, name)
        {
            Notes = custom.At("user_review").Str(20000),
            Status = ClearStates[(int)row.At("clear").Int(ClearStates.Length - 1)]
        };
        game.Aliases.AddRange(custom.At("aliases").Items().Select(a => a.Str()));
        game.Tags.AddRange(custom.At("tags").Items().Select(a => a.Str(200)));
        foreach (var (provider, sourceId, data) in facts)
        {
            if (provider is "vndb" or "bgm" or "nextmoe")
                game.Identity(provider == "bgm" ? "bangumi" : provider, sourceId);
            var original = First(data, "name", "title", "alttitle");
            if (game.Original.Length == 0) game.Original = original;
            foreach (var key in new[] { "name", "name_cn", "title", "alttitle" })
                if (data.At(key).ValueKind == JsonValueKind.String) game.Aliases.Add(data.At(key).Str());
        }
        if (facts.Length == 0)
        {
            game.Identity("vndb", row.At("vndb_id").Str(200));
            game.Identity("bangumi", row.At("bgm_id").Str(200));
        }
        var rating = custom.At("user_rating");
        if (rating.ValueKind != JsonValueKind.Number) rating = row.At("user_rating");
        if (rating.ValueKind == JsonValueKind.Number && rating.GetDouble() > 0) game.Rating = rating.GetDouble();
        var kind = row.At("launch_type").Str(100) is "" or "file" or "normal" or "local" ? "file" : "other";
        game.Installation(row.At("localpath").Str(2048), row.At("executable").Str(2048), kind);
        return game;
    }

    private static IEnumerable<(string Provider, string Id, JsonElement Data)> Sources(
        JsonElement game, IEnumerable<JsonElement>? sources)
    {
        if (sources is not null)
        {
            // A broken JSON document rejects the backup before recoverable per-ID errors.
            var documents = sources.Select(row => (Row: row, Data: Object(row.At("data")))).ToArray();
            foreach (var (row, data) in documents)
                yield return (row.At("source").Str(100), row.At("external_id").Str(200), data);
            yield break;
        }

        // Old backups store source objects directly on each game, sometimes encoded twice.
        foreach (var provider in new[] { "vndb", "bgm", "ymgal" })
        {
            var value = game.At(provider + "_data");
            if (value.ValueKind != JsonValueKind.String) continue;
            var sourceId = game.At(provider + "_id").Str(200);
            // The embedded field occupies one depth level of the original record.
            var data = Object(value, ImportJson.MaximumDepth - 1);
            if (data.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("EMPTY_SOURCE_DATA");
            yield return (provider, sourceId, Object(data));
        }
    }

    private static void ReadHistory(ImportRecord game, JsonElement totals, IEnumerable<JsonElement> sessions)
    {
        game.Total = checked(totals.At("total_time").Int(1_000_000_000) * 60);
        if (totals.At("session_count") is { ValueKind: JsonValueKind.Number } count)
            game.Count = count.Int(1_000_000_000);
        game.Last = Epoch(totals.At("last_played"));
        foreach (var row in sessions)
        {
            var start = Epoch(row.At("start_time"));
            var end = Epoch(row.At("end_time"));
            if (start is null || end is null)
                game.Issue("sessions", "INVALID_SESSION_KEPT_UNDATED");
            else
                game.Session(row.At("session_id").Str(200), start, end, checked(row.At("duration").Int(1_000_000_000) * 60));
        }

        // daily_stats derives from the same sessions. It only supplies missing detail.
        if (game.Sessions.Count != 0 || totals.At("daily_stats").ValueKind != JsonValueKind.String) return;
        foreach (var day in Object(totals.At("daily_stats")).Items())
        {
            if (DateOnly.TryParseExact(day.At("date").Str(100), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) && day.At("playtime").Int(1440) is > 0 and var minutes)
                game.Days.Add(new(date, minutes * 60));
        }
    }

    private static bool HasPendingJournal(InterchangeArchive archive, string member)
    {
        if (!archive.Entries.TryGetValue(member + "-journal", out var entry)) return false;
        // TRUNCATE leaves an empty journal; PERSIST invalidates its 28-byte header.
        // Only the database is copied, so SQLite cannot recover a pending transaction for us.
        using var input = entry.Open();
        Span<byte> header = stackalloc byte[28];
        int count = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return count != 0 && (count != header.Length || header.ContainsAnyExcept((byte)0));
    }

    private static string First(JsonElement element, params string[] keys) =>
        keys.Select(k => element.At(k).Str()).FirstOrDefault(s => s.Length > 0) ?? "";

    private static JsonElement Object(JsonElement value, int maxDepth = ImportJson.MaximumDepth)
    {
        if (value.ValueKind != JsonValueKind.String) return value;
        var json = value.Str(1024 * 1024);
        return json.Length == 0 ? default : ImportJson.Parse(System.Text.Encoding.UTF8.GetBytes(json), maxDepth: maxDepth);
    }

    private static DateTimeOffset? Epoch(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var n) && n > 0
        ? DateTimeOffset.FromUnixTimeSeconds(n)
        : null;

    private static HashSet<string> Tables(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' LIMIT 201";
        using var reader = command.ExecuteReader();
        var tables = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) tables.Add(reader.GetString(0));
        if (tables.Count > 200) throw new InvalidDataException("SQLITE_TABLE_LIMIT");
        return tables;
    }

    private static List<JsonElement> ReadTable(SqliteConnection db, string table, CancellationToken token)
    {
        if (table is not ("games" or "game_sources" or "game_statistics" or "game_sessions" or
            "collections" or "game_collection_link"))
            throw new InvalidDataException();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT * FROM \"" + table + "\" LIMIT 100001";
        command.CommandTimeout = 3;
        using var reader = command.ExecuteReader();
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var result = new List<JsonElement>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (result.Count >= 100000) throw new InvalidDataException("SQLITE_ROW_LIMIT");
            var row = new Dictionary<string, object?>(columns.Length);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                if (value is byte[] || value is string text && text.Length > 1024 * 1024)
                    throw new InvalidDataException("SQLITE_FIELD_LIMIT");
                row.Add(columns[i], value);
            }
            result.Add(ImportJson.Validate(JsonSerializer.SerializeToElement(row), token));
        }
        return result;
    }
}
