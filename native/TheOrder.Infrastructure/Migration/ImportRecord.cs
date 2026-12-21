using System.Globalization;
using System.Text.RegularExpressions;
using TheOrder.Application.Migrations;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Migration;

internal sealed class ImportRecord(string manager, string id, string name)
{
    internal string Original = "", Notes = "", Status = GameProgress.Default;
    internal List<string> Aliases = [], Tags = [], Categories = [];
    internal List<ImportedIdentity> Ids = [];
    internal List<ImportInstallation> Installations = [];
    internal List<ImportSession> Sessions = [];
    internal List<ImportDay> Days = [];
    internal List<ImportIssue> Issues = [];
    internal long Total;
    internal long? Count;
    internal bool? Favorite;
    internal double? Rating;
    internal DateTimeOffset? Added, Last;
    internal string? AddedLocal, LastLocal;
    internal bool Review;

    private string? recordKey;
    internal void Issue(string field, string code) =>
        Issues.Add(new(recordKey ??= ImportHash.Key(manager, id), field, code));

    internal void Identity(string provider, string raw)
    {
        if (raw.Length == 0) return;
        var value = provider == "vndb" && CatalogIds.IsStoredNumber(raw)
            ? "v" + raw
            : raw;
        var identity = new ImportedIdentity(provider, value);
        if (!MigrationLineage.Identity(identity))
        {
            Issue("identity", "INVALID_EXTERNAL_ID_IGNORED");
            return;
        }
        if (Ids.Any(i => i.Provider == provider && i != identity))
        {
            Review = true;
            Issue("identity", "SOURCE_IDENTITY_CONFLICT");
        }
        else if (!Ids.Contains(identity)) Ids.Add(identity);
    }

    internal void IdentityFromLink(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.UserInfo.Length > 0 || !url.IsDefaultPort)
            return;
        var path = url.AbsolutePath.Trim('/');
        if (url.Host is "vndb.org" or "www.vndb.org" &&
            CatalogIds.IsStoredVndb(path))
            Identity("vndb", path);
        if (url.Host is "bgm.tv" or "bangumi.tv" or "chii.in" &&
            Regex.IsMatch(path, "^subject/[1-9][0-9]{0,9}$", RegexOptions.CultureInvariant))
            Identity("bangumi", path[8..]);
        if (url.Host == "store.steampowered.com" &&
            Regex.Match(path, "^app/([1-9][0-9]{0,9})(/|$)", RegexOptions.CultureInvariant) is { Success: true } match)
            Identity("steam", match.Groups[1].Value);
    }

    internal void Installation(string folder, string executable, string kind = "file")
    {
        if (folder.Length == 0 && executable.Length == 0) return;
        var safe = ImportPaths.Folder(folder);
        if (safe is null && ImportPaths.Folder(executable) is { } full &&
            full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            safe = full[..full.LastIndexOf('\\')];
        if (safe is null)
        {
            Issue("installation", "INVALID_OR_UNRESOLVED_INSTALLATION_PATH");
            return;
        }
        var exe = kind == "file" ? ImportPaths.Executable(safe, executable) : null;
        if (executable.Length > 0 && exe is null)
            Issue("executable", "UNSAFE_EXECUTABLE_NOT_IMPORTED");
        if (!Installations.Any(i => ImportPaths.Key(i.Folder) == ImportPaths.Key(safe)))
            Installations.Add(new(id + ":" + Installations.Count, safe, exe));
    }

    internal static DateTimeOffset? Timestamp(string value) =>
        Regex.IsMatch(value, @"(Z|[+-]\d\d:\d\d)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result) &&
            result.Year is >= 2 and <= 9998
            ? result
            : null;

    internal void Session(string key, DateTimeOffset? start, DateTimeOffset? end, long? seconds = null)
    {
        if (start is not { Year: >= 2 and <= 9998 } a || end is not { Year: >= 2 and <= 9998 } b ||
            b <= a || (b - a).TotalDays > 366)
        {
            Issue("sessions", "INVALID_OR_UNZONED_SESSION_KEPT_UNDATED");
            return;
        }
        var duration = seconds ?? (long)(b - a).TotalSeconds;
        if (duration <= 0 || duration > (b - a).TotalSeconds)
        {
            Issue("sessions", "INVALID_SESSION_DURATION_KEPT_UNDATED");
            return;
        }
        Sessions.Add(new(key, a, b, duration));
    }

    internal ImportGame Finish()
    {
        if (ImportValidation.HasOverlappingSessions(Sessions)
            || Sessions.Select(s => s.SourceId).Distinct().Count() != Sessions.Count
            || Days.Select(d => d.Date).Distinct().Count() != Days.Count
            || Sessions.Sum(s => s.Seconds) + Days.Sum(d => d.Seconds) > Total)
        {
            Review = true;
            Issue("history", "SOURCE_TIME_ACCOUNTING_CONFLICT");
            Sessions.Clear();
            Days.Clear();
        }
        var result = Snapshot();
        // Validate each record independently so corruption does not hide the rest of a backup.
        ImportValidation.ValidateGame(result);
        return result;
    }

    // PotatoVN cannot be validated until the category and installation files have been joined.
    internal ImportGame Snapshot() => new(id, name, Original,
        [.. Aliases.Where(a => a.Length > 0 && a != name).Distinct().Take(ImportValidation.MaximumLabels)], [.. Ids], [.. Installations],
        [.. Categories.Distinct().Take(ImportValidation.MaximumLabels)], [.. Tags.Distinct().Take(ImportValidation.MaximumLabels)], Status, Rating,
        Favorite, Notes, Total, Count, [.. Days], [.. Sessions], Last, Added,
        LastLocal, AddedLocal, null, [.. Issues])
    { NeedsReview = Review };

    internal static ImportDataset Dataset<T>(string manager, string digest, IEnumerable<T> rows,
        Func<T, ImportGame> parse, CancellationToken token, int firstRowNumber = 1)
    {
        var games = ImmutableArray.CreateBuilder<ImportGame>();
        var issues = ImmutableArray.CreateBuilder<ImportIssue>();
        var count = 0;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (++count > ImportValidation.MaximumGames) throw new InvalidDataException("SOURCE_GAME_LIMIT");
            try
            {
                games.Add(parse(row));
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or
                FormatException or OverflowException or ArgumentException)
            {
                issues.Add(new(ImportHash.Key(manager, "row-" + (count - 1 + firstRowNumber)), "record", "INVALID_SOURCE_RECORD"));
            }
        }
        return new(manager, MigrationFormats.Format(manager), digest, count, games.ToImmutable(), issues.ToImmutable());
    }
}
