using System.Collections.Immutable;
using TheOrder.Domain;

namespace TheOrder.Application;

public sealed partial class OfflineLibraryClient : IPersonalSyncLibrary
{
    Task<ImmutableArray<LibraryEntry>> IPersonalSyncLibrary.SnapshotAsync(CancellationToken cancellation)
    { cancellation.ThrowIfCancellationRequested(); return Task.FromResult(Required().Snapshot.Entries); }
    async Task IPersonalSyncLibrary.ApplyStateAsync(LibraryEntry expected, string status, CancellationToken cancellation)
        => await Required().ApplySyncStateAsync(expected, status, cancellation).ConfigureAwait(false);
    Task<LibraryExtrasDetails> IPersonalSyncLibrary.ReadAssociationAsync(string entryId, CancellationToken cancellation)
        => Required().ExtrasAsync(entryId, cancellation);
    async Task IPersonalSyncLibrary.RepairAssociationAsync(LibraryExtrasDetails details, string oldId, WorkMetadata canonical, bool confirmed, CancellationToken cancellation)
        => await Required().RepairCatalogAssociationAsync(details, oldId, canonical, confirmed, cancellation).ConfigureAwait(false);
    async Task<string> IPersonalSyncLibrary.AddWishlistAsync(WorkMetadata metadata, CancellationToken cancellation)
        => (await Required().AddAsync(metadata, cancellation).ConfigureAwait(false)).Value.Id;
}
public sealed partial class TransactionalLibrary
{
    public Task<CommitResult<bool>> ApplySyncStateAsync(LibraryEntry expected, string status, CancellationToken cancellation)
        => Mutate(games =>
        {
            if (expected.Id is null || !lifecycles.TryGetValue(expected.Id, out var life)) throw new StaleLibraryRequestException();
            var currentEntry = games[life.Index];
            if (CollectionUpdate.NextMoeWorkId(expected) is not { } workId || CollectionUpdate.NextMoeWorkId(currentEntry) != workId
                || currentEntry.Status != expected.Status) throw new StaleLibraryRequestException();
            _ = PersonalSyncPlanning.CloudStatus(status);
            return (games.SetItem(life.Index, currentEntry with { Status = status }), true);
        }, cancellation);
}
