namespace TheOrder.Application.Migrations;

public static class ImportValidation
{
    public const int MaximumLabels = 100;
    public const int MaximumGames = 10000;
    public const long MaximumArchiveBytes = 512L * 1024 * 1024;

    public static void Validate(ImportDataset d)
    {
        if (!MigrationFormats.Valid(d.Manager, d.Format) || !MigrationLineage.Digest(d.DocumentDigest)
            || d.Games.IsDefault || d.Games.Length > MaximumGames || d.RawCount < d.Games.Length ||
            d.RawCount > MaximumGames
            || d.Issues.IsDefault || d.Issues.Length > 100000 || d.Exclusions.IsDefault ||
            d.Exclusions.Length > d.RawCount
            || d.Exclusions.Any(e => e is null || e.Name.Length is 0 or > 2000 || e.Name.Contains('\0')
                || e.RecordKey.Length != 20 || !e.RecordKey.All(Uri.IsHexDigit) ||
                e.Reason != "NON_GALGAME_OR_UNVERIFIED_IDENTITY_EXCLUDED"))
            throw new InvalidDataException("Invalid import dataset.");
        foreach (var game in d.Games) ValidateGame(game);
    }

    public static void ValidateGame(ImportGame game)
    {
        if (game is null || string.IsNullOrWhiteSpace(game.SourceId) || game.SourceId.Length > 200 ||
            string.IsNullOrWhiteSpace(game.Name) || game.Name.Length > 2000 ||
            game.Notes.Length > 20000 || game.Notes.Contains('\0') || !GameProgress.Valid(game.Status) ||
            game.Rating is { } rating && (!double.IsFinite(rating) || rating is < 0 or > 10))
            throw new InvalidDataException("Invalid import game.");

        if (game.TotalSeconds is < 0 or > MigrationLineage.MaxSeconds || game.PlayCount is < 0 or > 1_000_000_000 ||
            game.Installations.IsDefault || game.Installations.Length > 100 ||
            game.Days.IsDefault || game.Days.Length > MigrationLineage.MaxDatedRows ||
            game.Sessions.IsDefault || game.Sessions.Length > MigrationLineage.MaxDatedRows ||
            !MigrationLineage.ValidIdentities(game.Identities) || game.Issues.IsDefault ||
            game.Categories.IsDefault || game.Categories.Length > MaximumLabels || game.Tags.IsDefault || game.Tags.Length > MaximumLabels ||
            game.Aliases.IsDefault || game.Aliases.Length > MaximumLabels)
            throw new InvalidDataException("Invalid import game.");

        foreach (var installation in game.Installations)
        {
            if (ImportPaths.Folder(installation.Folder) is null ||
                installation.Executable is { } exe && ImportPaths.Executable(installation.Folder, exe) != exe)
                throw new InvalidDataException("Unsafe import installation.");
        }

        ValidateHistory(game);
    }

    private static void ValidateHistory(ImportGame game)
    {
        if (game.Days.IsEmpty && game.Sessions.IsEmpty) return;
        long remaining = game.TotalSeconds;
        var dates = new HashSet<DateOnly>();
        foreach (var day in game.Days)
        {
            if (day is null || day.Seconds is <= 0 or > 86400 || !dates.Add(day.Date))
                throw new InvalidDataException("Inconsistent source time accounting.");
            remaining -= day.Seconds;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in game.Sessions)
        {
            if (session is null || string.IsNullOrWhiteSpace(session.SourceId) || session.SourceId.Length > 200 ||
                session.SourceId.Any(char.IsControl) || !ids.Add(session.SourceId) ||
                !MigrationLineage.ValidSession(session.Start, session.End, session.Seconds))
                throw new InvalidDataException("Inconsistent source time accounting.");
            remaining -= session.Seconds;
        }

        if (remaining < 0) throw new InvalidDataException("Inconsistent source time accounting.");
        if (HasOverlappingSessions(game.Sessions))
            throw new InvalidDataException("Overlapping source sessions.");
    }

    public static bool HasOverlappingSessions(IEnumerable<ImportSession> sessions)
    {
        var ordered = sessions.OrderBy(s => s.Start).ToArray();
        for (int i = 1; i < ordered.Length; i++)
            if (ordered[i].Start < ordered[i - 1].End) return true;
        return false;
    }
}
