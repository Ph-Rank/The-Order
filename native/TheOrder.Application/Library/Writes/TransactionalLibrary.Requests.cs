namespace TheOrder.Application;

// The issuer owns the reservation. Leaving the request scope releases it on
// redirects, rejected confirmations and exceptions as well as on success.
public sealed class RequestToken : IAsyncDisposable
{
    private volatile TransactionalLibrary? owner;
    internal string GameId { get; }
    public Guid Generation { get; }
    internal long Revision { get; }
    internal CancellationTokenRegistration Registration;
    internal Task? Cleanup; // Shared by cancellation and completion under admission.

    internal RequestToken(TransactionalLibrary owner, string gameId, Guid generation, long revision)
    {
        this.owner = owner;
        GameId = gameId;
        Generation = generation;
        Revision = revision;
    }

    public ValueTask DisposeAsync() => new(owner?.FinishRequestAsync(this) ?? Task.CompletedTask);

    internal bool BelongsTo(TransactionalLibrary library) => owner == library;

    internal void Retire()
    {
        Registration.Unregister();
        Registration = default;
        owner = null;
    }
}

public sealed class StaleLibraryRequestException() : InvalidOperationException(UiText.Get("条目或请求已变化，请重新开始操作。"));

public sealed partial class TransactionalLibrary
{
    // Only entries with an outstanding or completed lookup need a slot. Keep
    // the completed revision so that a slower request cannot win after a retry.
    private readonly record struct RequestSlot(long Revision, RequestToken? Pending = null);

    private readonly Dictionary<string, RequestSlot> requests = new(StringComparer.Ordinal);

    public Task<RequestToken> BeginRequestAsync(string id, LibrarySnapshot origin,
        CancellationToken cancellation = default)
    {
        var expected = origin.VersionOf(id) ?? throw new InvalidDataException(UiText.Get("游戏不存在。"));
        return Enqueue(() => IssueRequest(RequireVersion(id, expected), cancellation), cancellation);
    }

    // A lookup survives a row move. Changing its evidence, removing the entry or
    // re-creating the same ID starts a new generation and invalidates the old slot.
    private RequestSlot RequestFor(string id)
        => requests.TryGetValue(id, out var active) ? active : new(current.Origins[EntryIndex(id)].EvidenceRevision);

    private void RetireObsoleteRequests()
    {
        foreach (var (id, slot) in requests)
        {
            int index = current.IndexOf(id);
            if (index >= 0 && current.Origins[index].EvidenceRevision <= slot.Revision) continue;
            requests.Remove(id);
            slot.Pending?.Retire();
        }
    }

    // Both online lookups and recognition commits issue tokens inside the writer queue.
    private RequestToken IssueRequest(int index, CancellationToken cancellation)
    {
        string id = current.Entries[index].Id;
        var token = new RequestToken(this, id, current.Origins[index].Version.Generation, ++revision);
        token.Registration = cancellation.Register(() => _ = FinishRequestAsync(token));
        requests.GetValueOrDefault(id).Pending?.Retire();
        requests[id] = new(token.Revision, token);
        return token;
    }

    public Task FinishRequestAsync(RequestToken token, CancellationToken cancellation = default)
    {
        // Cleanup survives cancellation. Shutdown already clears all pending registrations.
        lock (admission)
        {
            if (!token.BelongsTo(this) || shutdown != null) return Task.CompletedTask;
            return token.Cleanup ??= Enqueue(() =>
            {
                if (requests.GetValueOrDefault(token.GameId).Pending != token) return false;
                token.Retire();
                requests[token.GameId] = new(token.Revision);
                return true;
            }, CancellationToken.None);
        }
    }

    private void AssertToken(string id, RequestToken token)
    {
        if (token == null || requests.GetValueOrDefault(id).Pending != token)
            throw new StaleLibraryRequestException();
    }

    // Compare committed evidence, never a serialized library or an unvalidated proposed edit.
    // Installation order and manual bindings can affect recognition. Playtime, launch
    // arguments and personal ratings must not invalidate an unrelated lookup.
    private static bool SameRecognitionEvidence(LibraryEntry a, LibraryEntry b)
    {
        if (a.Name != b.Name || a.NameIsCustom != b.NameIsCustom || a.CollectionBindings != b.CollectionBindings
            || a.PreferredInstallationId != b.PreferredInstallationId ||
            a.Installations.Length != b.Installations.Length)
            return false;
        for (int i = 0; i < a.Installations.Length; i++)
        {
            var x = a.Installations[i];
            var y = b.Installations[i];
            if (x.Id != y.Id || x.Folder != y.Folder || x.Executable != y.Executable || x.SteamAppId != y.SteamAppId)
                return false;
        }
        return WorkMetadata.SameLibraryFacts(a.Metadata, b.Metadata);
    }

    public Task<RecognitionEntrySnapshot> CaptureRecognitionAsync(string id, CancellationToken cancellation = default)
        => Enqueue(() => CaptureRecognition(id), cancellation);

    private RecognitionEntrySnapshot CaptureRecognition(string id)
    {
        int index = EntryIndex(id);
        var generation = current.Origins[index].Version.Generation;
        return new(current.Entries[index], new(epoch, generation, RequestFor(id).Revision));
    }

    private bool RecognitionCurrent(RecognitionEntrySnapshot snapshot)
    {
        var id = snapshot.Entry.Id;
        int index = current.IndexOf(id);
        return index >= 0 && snapshot.Lifecycle.Epoch == epoch && snapshot.Lifecycle.Request == 0
            && current.Origins[index].Version.Generation == snapshot.Lifecycle.Generation
            && RequestFor(id).Revision == snapshot.Lifecycle.Revision;
    }

    public Task<bool> IsRecognitionCurrentAsync(RecognitionEntrySnapshot snapshot,
        CancellationToken cancellation = default)
        => Enqueue(() => RecognitionCurrent(snapshot), cancellation);

    // Check the whole review page in one queue turn. Applying a result still
    // rechecks its exact lifecycle together with issuing the commit token below.
    internal Task<Guid[]> StaleResultsAsync(RecognitionResult[] results, CancellationToken cancellation)
        => Enqueue(() => results.Where(r => !RecognitionCurrent(r.Input))
            .Select(r => r.Generation).ToArray(), cancellation);

    // The review application layer alone calls this. Validation and token issuance share the
    // transaction queue, eliminating the check-then-BeginRequest race. Recognition never receives it.
    public Task<RequestToken> BeginRecognitionCommitAsync(RecognitionEntrySnapshot snapshot,
        CancellationToken cancellation = default)
        => Enqueue(() =>
        {
            if (!RecognitionCurrent(snapshot)) throw new StaleLibraryRequestException();
            return IssueRequest(EntryIndex(snapshot.Entry.Id), cancellation);
        }, cancellation);
}
