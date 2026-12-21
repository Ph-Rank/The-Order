namespace TheOrder.Application.Migrations;

// Preview and commit use this exact projection. A decision can fill missing
// fields, but it cannot authorize a different history policy by itself.
internal static class MigrationProjection
{
    internal static LibraryEntry Apply(ImportRow row, ImportGame game, ImportDataset dataset,
        LibraryEntry? old, string now)
    {
        var previous = old?.MigrationOrigins.FirstOrDefault(o => o.Manager == dataset.Manager &&
            o.RecordId == game.SourceId);
        var entry = old is null
            ? Create(row.GameId, dataset.Manager, game, now)
            : Fill(old, row.Fields, game);

        ImportedHistoryDates? dates = null;
        if (old is null || row.Fields.Contains("history"))
        {
            (entry, dates) = MigrationHistoryDates.Import(entry, dataset.Manager, game, now);
        }
        else if (row.Fields.Contains("history-total"))
        {
            if (row.Review?.History != ImportHistoryChoice.UseSourceTotal ||
                !MigrationReview.CanUseSourceTotal(old, game.TotalSeconds))
                throw new InvalidDataException("Historical total requires explicit review.");

            // Only the undated remainder changes. Keep dated sessions, manual corrections and counts.
            entry = entry with { TotalPlaySeconds = game.TotalSeconds - ManualPlaytime.SumActive(old.ManualPlaytime) };
        }
        else if (row.Fields.Contains("history-add") || row.Fields.Contains("history-dates"))
        {
            var addition = MigrationHistoryDates.Build(old, dataset.Manager, game, now);
            ValidateAddition(row, game, old, previous, addition);
            long daily = MigrationHistoryDates.AddedDailySeconds(old, addition);
            entry = entry with
            {
                TotalPlaySeconds = checked(old.TotalPlaySeconds + addition.AdditionalSeconds - daily),
                Sessions = addition.Sessions,
                ManualPlaytime = addition.ManualPlaytime
            };
            dates = addition.Coverage;
        }

        var origin = RecordOrigin(row, game, dataset, old, entry, previous, dates, now);
        var origins = entry.MigrationOrigins;
        return entry with
        {
            MigrationOrigins = previous is null ? origins.Add(origin) : origins.Replace(previous, origin)
        };
    }

    private static LibraryEntry Create(string id, string manager, ImportGame game, string now)
    {
        var installations = game.Installations.Select(i => new Installation(
            "import-" + ImportHash.Key(manager, game.SourceId + ":" + i.SourceId),
            i.Folder, i.Executable, [])).ToImmutableArray();

        var addedAt = game.AddedAt is { } added ? NativeSession.Format(added) : now;
        return new LibraryEntry(id, game.Name, addedAt)
        {
            NameIsCustom = true,
            Installations = installations,
            PreferredInstallationId = installations.FirstOrDefault()?.Id,
            Status = game.Status,
            PersonalRating = game.Rating,
            Favorite = game.Favorite ?? false,
            Categories = game.Categories,
            CustomTags = game.Tags,
            Notes = game.Notes,
            LastPlayedAt = game.LastPlayed is { } last ? NativeSession.Format(last) : null
        };
    }

    private static LibraryEntry Fill(LibraryEntry entry, ImmutableArray<string> fields, ImportGame game)
    {
        string? lastPlayed = entry.LastPlayedAt;
        if (fields.Contains("lastPlayed"))
        {
            var date = fields.Contains("history-add") || fields.Contains("history-dates")
                ? MigrationHistoryDates.LastPlayed(game) : game.LastPlayed;
            lastPlayed = NativeSession.Format(date!.Value);
        }

        return entry with
        {
            Status = fields.Contains("status") ? GameProgress.Higher(entry.Status, game.Status) : entry.Status,
            Notes = fields.Contains("notes") ? game.Notes : entry.Notes,
            PersonalRating = fields.Contains("rating") ? game.Rating : entry.PersonalRating,
            RatingAspects = fields.Contains("rating") ? null : entry.RatingAspects,
            Favorite = entry.Favorite || fields.Contains("favorite"),
            Categories = fields.Contains("categories") ? [.. entry.Categories.Union(game.Categories)] : entry.Categories,
            CustomTags = fields.Contains("tags") ? [.. entry.CustomTags.Union(game.Tags)] : entry.CustomTags,
            LastPlayedAt = lastPlayed
        };
    }

    private static void ValidateAddition(ImportRow row, ImportGame game, LibraryEntry old,
        MigrationOrigin? previous, MigrationHistoryAddition addition)
    {
        if (row.Fields.Contains("history-dates") && previous is not null && addition.NewlyDatedSeconds > 0 &&
            MigrationHistoryDates.CanRepair(previous, MigrationReview.RecordMatch(previous, game).Reviewed, game))
        {
            if (addition.AdditionalSeconds != 0) throw new InvalidDataException("Date repair cannot add time.");
            return;
        }

        if (row.Review?.History != ImportHistoryChoice.AddSourceTotal ||
            !MigrationReview.CanAddSeconds(old, addition.AdditionalSeconds))
            throw new InvalidDataException("Historical addition requires explicit review.");
    }

    private static MigrationOrigin RecordOrigin(ImportRow row, ImportGame game, ImportDataset dataset,
        LibraryEntry? old, LibraryEntry entry, MigrationOrigin? previous, ImportedHistoryDates? dates, string now)
    {
        var digest = ImportHash.Of(game);
        var review = previous?.Review;
        if (row.Review is { } choice)
        {
            (string history, long? accounted) = choice.History switch
            {
                ImportHistoryChoice.AddSourceTotal => ("add-source-total",
                    Math.Max(game.TotalSeconds, MigrationReview.Accounted(previous))),
                ImportHistoryChoice.UseSourceTotal => ("use-source-total", game.TotalSeconds),
                _ => ("keep-existing", review?.AccountedSourceSeconds)
            };
            review = new(digest, dataset.DocumentDigest, choice.TargetKey!, choice.IdentityAndVersionConfirmed,
                history, old?.EffectivePlaySeconds ?? 0, entry.EffectivePlaySeconds, now)
            {
                AccountedSourceSeconds = accounted
            };
        }

        // These member names are part of the stored field digest.
        ImportedField Receipt(string f) => new(f, SourceField(dataset, f),
            ImportHash.Of(new { f, value = Value(entry, f), game.OriginalName, game.Aliases, game.Identities }));

        // On reimport the original evidence (including field digests) remains immutable.
        if (previous is not null)
        {
            var fields = previous.Fields;
            if (row.Fields.Contains("history-pending") && !fields.Any(f => f.Target == "history-pending"))
                fields = fields.Add(Receipt("history-pending"));

            return previous with
            {
                Fields = fields,
                ProgressUpdate = row.Fields.Contains("status")
                    ? new(entry.Status, dataset.DocumentDigest, digest, now) : previous.ProgressUpdate,
                Review = review,
                HistoryDates = dates ?? previous.HistoryDates
            };
        }

        string precision = game.Precision switch
        {
            ImportTimePrecision.DailyAggregate => "daily-aggregate",
            ImportTimePrecision.Sessions => "sessions",
            ImportTimePrecision.SessionsAndDailyAggregate => "sessions-and-daily-aggregate",
            _ => "undated-total"
        };
        return new(dataset.Manager, game.SourceId, digest, dataset.DocumentDigest, dataset.Format, now,
            game.OriginalName, game.Aliases, game.Identities, [.. row.Fields.Select(Receipt)], precision,
            game.TotalSeconds, game.PlayCount, game.LocalLastPlayed, game.LocalAddedAt, game.Edition, dataset.SourceTimeZone)
        {
            HistoryDates = dates,
            Review = review
        };
    }

    private static string SourceField(ImportDataset dataset, string field)
    {
        var potatoName = field switch
        {
            "name" => "Name.Value",
            "status" => "PlayType",
            "rating" => "MyRate",
            "favorite" => "source favorite",
            "categories" => "data.categoryGroups.json",
            "tags" => "Tags.Value",
            "notes" => "Comment",
            "installations" => "data.galgameSources.json / Path / ExePath",
            "history" => "TotalPlayTime / PlayedTime",
            "history-total" => "TotalPlayTime; explicitly reviewed cumulative total",
            "lastPlayed" => "LastPlayTime",
            "addedAt" => "AddTime",
            "lineage" => "Uuid / Ids / OriginalName / ChineseName",
            "history-add" => "source cumulative seconds; explicitly reviewed addition, deduplicated by source record",
            "history-dates" => "dated history of a previously reviewed addition; total unchanged",
            "history-pending" => "unresolved cumulative time conflict; no time mutation",
            _ => throw new KeyNotFoundException(field)
        };
        return dataset.Manager == "potatovn" ? potatoName : dataset.Format + ": " + field;
    }

    private static object? Value(LibraryEntry e, string field) => field switch
    {
        "name" => e.Name,
        "status" => e.Status,
        "rating" => e.PersonalRating,
        "favorite" => e.Favorite,
        "categories" => e.Categories,
        "tags" => e.CustomTags,
        "notes" => e.Notes,
        "installations" => e.Installations,
        "history" or "history-total" or "history-add" or "history-dates" => new
        {
            e.TotalPlaySeconds,
            e.ManualPlaytime,
            e.Sessions,
            e.PlayCount
        },
        "lastPlayed" => e.LastPlayedAt,
        "addedAt" => e.AddedAt,
        _ => null
    };
}
