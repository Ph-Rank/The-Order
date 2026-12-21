using System.Globalization;

namespace TheOrder.Application;

public sealed partial class TransactionalLibrary
{
    public Task<CommitResult<LibraryEntry>> UpdateAsync(string id, PersonalPatch p,
        CancellationToken cancellation = default)
        => MutateEntry(id, e => ApplyPersonalPatch(e, p,
            p.PreferredInstallationId.Or(e.PreferredInstallationId)), cancellation);

    public Task<CommitResult<LibraryEntry>> SaveLocalCoverAsync(GameDetails details, LocalCover? cover,
        CancellationToken cancellation = default)
        => MutateEntry(details.Id, entry =>
        {
            ValidateCover(details, entry);
            return entry with { LocalCover = cover, CoverChoice = null };
        }, cancellation);

    private void ValidateCover(GameDetails details, LibraryEntry entry)
    {
        RequireVersion(entry.Id, details.Version);
        if (details.Entry.LocalCover != entry.LocalCover || details.Entry.CoverChoice != entry.CoverChoice ||
            details.WorkId != entry.Metadata?.Id)
            throw new StaleLibraryRequestException();
    }

    // The caller supplies revalidated catalog data, never a URL taken from a View.
    // Personal fields and accounting remain untouched; only the cover part of metadata is refreshed.
    public Task<CommitResult<LibraryEntry>> SaveRemoteCoverAsync(GameDetails details, WorkMetadata work,
        string? coverId,
        CancellationToken cancellation = default, Action? precommit = null) => MutateEntry(details.Id, entry =>
        {
            ValidateCover(details, entry);
            if (entry.Metadata is null || work.Id != details.WorkId)
                throw new StaleLibraryRequestException();
            work = codec.NormalizeWork(work);
            var selected = coverId is null ? null : work.Covers?.FirstOrDefault(c => c.Id == coverId)
                ?? throw new InvalidDataException(UiText.Get("这张封面已不可用，请重新打开封面选择。"));
            var changed = entry with
            {
                LocalCover = null,
                CoverChoice = selected is null ? null : new(work.Id, selected),
                Metadata = entry.Metadata with
                {
                    CoverUrl = work.CoverUrl,
                    Covers = work.Covers,
                    FetchedAt = work.FetchedAt
                }
            };
            return changed;
        }, cancellation, precommit: precommit);

    public Task<CommitResult<LibraryEntry>> SavePersonalAsync(GameDetails details, PersonalPatch patch,
        CancellationToken cancellation = default)
        => Mutate(games =>
        {
            int index = RequireVersion(details.Id, details.Version);
            var e = games[index];
            if (!details.MatchesPersonal(e)) throw new StaleLibraryRequestException();
            var changed = ApplyPersonalPatch(e, patch, e.PreferredInstallationId);
            return (games.SetItem(index, changed), changed);
        }, cancellation);

    private LibraryEntry ApplyPersonalPatch(LibraryEntry entry, PersonalPatch patch, string? preferredInstallationId)
    {
        var changed = patch.ApplyTo(entry, preferredInstallationId);
        // Single-entry edit results include the same normalization as the persisted library.
        return codec.Decode(codec.Encode([changed], now()))[0];
    }

    // Check all IDs before touching any row. One selection commits in shelf order, as a single transaction.
    public Task<CommitResult<ImmutableArray<CollectionEdit>>> UpdateBatchAsync(ImmutableArray<string> ids,
        BulkPersonalPatch patch, CancellationToken cancellation = default)
        => Mutate(games =>
        {
            if (!BulkPersonalPatch.SupportsCount(ids.Length) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
                throw new InvalidDataException(UiText.Format($"批量修改请选择 1 至 {BulkPersonalPatch.MaxEntries} 个不重复条目。"));
            var normalized = patch.Normalize();
            var indices = ids.Select(current.IndexOf).Order().ToArray();
            if (indices[0] < 0) throw new StaleLibraryRequestException();
            var candidate = games.ToBuilder();
            var edits = ImmutableArray.CreateBuilder<CollectionEdit>();
            foreach (int index in indices)
            {
                var entry = games[index];
                var updated = normalized.ApplyTo(entry);
                var edit = CollectionEdit.From(updated, entry.Status, entry.PersonalRating, entry.RatingAspects);
                if (edit.Fields != CollectionFields.None) edits.Add(edit);
                candidate[index] = updated;
            }
            return (candidate.MoveToImmutable(), edits.ToImmutable());
        }, cancellation);

    private Task<CommitResult<LibraryEntry>> MutateExtras(GameDetails details, Func<LibraryEntry, LibraryEntry> edit,
        CancellationToken cancellation) => MutateEntry(details.Entry.Id, e =>
    {
        RequireVersion(e.Id, details.Version);
        var original = details.Entry;
        if (!e.ManualPlaytime.SequenceEqual(original.ManualPlaytime) || !e.GuidePaths.SequenceEqual(original.GuidePaths)
            || e.CollectionBindings != original.CollectionBindings ||
            !WorkMetadata.SameLibraryFacts(e.Metadata, original.Metadata)
            || !MetadataMix.SameSources(e.MetadataMix, original.MetadataMix))
            throw new StaleLibraryRequestException();

        var updated = edit(e);
        if (!ReferenceEquals(updated, e)) updated.ValidateExtensions();
        return updated;
    }, cancellation);

    public Task<CommitResult<LibraryEntry>> AddManualTimeAsync(GameDetails details, DateOnly date,
        long seconds, string note, TimeZoneInfo zone,
        bool replaceDay = false, CancellationToken cancellation = default) => MutateExtras(details, e =>
    {
        if (e.HasOpenSession()) throw new SessionConflictException("请先结束或恢复本作品的计时，再修正时长。");
        if (replaceDay && e.TotalPlaySeconds != details.Entry.TotalPlaySeconds)
            throw new StaleLibraryRequestException();
        var existing = PlaytimeStatistics.Build([e], zone).Days.Where(x => x.Date == date).Sum(x => x.Seconds);
        long delta = replaceDay ? checked(seconds - existing) : seconds;
        if (Math.Abs((decimal)delta) > ManualPlaytime.MaxAdjustmentSeconds || existing + delta < 0 ||
            delta == 0 || date.Year < 1900 ||
            date > DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime))
            throw new InvalidDataException("日期或修正时长无效；当天与累计时长不能为负数，也不能补记未来日期。");
        return e with
        {
            ManualPlaytime = e.ManualPlaytime
                .Add(new(newId(), date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), delta, note, now()))
        };
    }, cancellation);

    public Task<CommitResult<LibraryEntry>> UndoManualTimeAsync(GameDetails details, string recordId,
        CancellationToken cancellation = default) => MutateExtras(details, e =>
    {
        if (e.HasOpenSession()) throw new SessionConflictException("请先结束或恢复本作品的计时。");
        var record = e.ManualPlaytime.FirstOrDefault(x => x.Id == recordId && !x.Undone) ??
            throw new InvalidDataException("这条修正已撤回或不存在。");
        var changed = e with { ManualPlaytime = e.ManualPlaytime.Replace(record, record with { Undone = true }) };
        if (PlaytimeStatistics.Build([changed], TimeZoneInfo.Local).Days.Any(x => x.Seconds < 0))
            throw new InvalidDataException("后续修正依赖这条记录，请先撤回后续修正。");
        return changed;
    }, cancellation);

    public Task<CommitResult<LibraryEntry>> SaveGuideAsync(GameDetails details, string? path,
        CancellationToken cancellation = default, string? remove = null) => MutateExtras(details, e =>
    {
        if (path is not null) LocalDocuments.RequireGuide(path);
        if (remove is not null) return e with { GuidePaths = e.GuidePaths.Remove(remove) };
        if (path is null) return e with { GuidePaths = [] };
        return e with { GuidePaths = [.. e.GuidePaths.Append(path).Distinct(StringComparer.OrdinalIgnoreCase)] };
    }, cancellation);

    public Task<CommitResult<LibraryEntry>> ReplaceGuideAsync(GameDetails details, string oldPath, string newPath,
        CancellationToken cancellation = default) => MutateExtras(details, entry =>
    {
        int index = entry.GuidePaths.IndexOf(oldPath);
        if (index < 0) throw new StaleLibraryRequestException();
        LocalDocuments.RequireGuide(newPath);
        var paths = entry.GuidePaths.SetItem(index, newPath);
        return entry with { GuidePaths = [.. paths.Distinct(StringComparer.OrdinalIgnoreCase)] };
    }, cancellation);

    internal Task ApplySyncStatesAsync((GameDetails Expected, string Status)[] updates, CancellationToken cancellation)
        => Mutate(games =>
        {
            ImmutableArray<LibraryEntry>.Builder? changed = null;
            foreach (var (expected, status) in updates)
            {
                int index = RequireVersion(expected.Id, expected.Version);
                var entry = games[index];
                if (expected.NextMoeCollectionId is not { } workId || CollectionIdentity.NextMoe(entry) != workId
                    || entry.Status != expected.Entry.Status)
                    throw new StaleLibraryRequestException();
                _ = PersonalSyncPlanning.CloudStatus(status);
                if (entry.Status != status)
                    (changed ??= games.ToBuilder())[index] = entry with { Status = status };
            }
            return (changed?.MoveToImmutable() ?? games, true);
        }, cancellation, skipUnchanged: true);
}
