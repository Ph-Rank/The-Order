namespace TheOrder.Application;

// Stored in v1 review files. A live capture uses Revision alone. Preserve old
// request numbers for round trips, but never accept them as current authority.
public sealed record RecognitionLifecycle(Guid Epoch, Guid Generation, long Revision, long Request = 0);

public sealed record RecognitionEntrySnapshot(LibraryEntry Entry, RecognitionLifecycle Lifecycle)
{
    public RecognitionMode Mode { get; init; }

    // Keep the authoritative snapshot intact. A provider name is not independent local evidence.
    [System.Text.Json.Serialization.JsonIgnore]
    public LibraryEntry EvidenceEntry => Mode == RecognitionMode.Reidentify && Entry.Metadata is not null &&
        Entry.NameIsCustom != true
        ? Entry with { Name = "", Metadata = null } : Entry;
}

public interface IRecognitionLibrarySource
{
    Task<RecognitionEntrySnapshot> CaptureRecognitionAsync(string id, CancellationToken cancellation);

    Task<bool> IsRecognitionCurrentAsync(RecognitionEntrySnapshot snapshot, CancellationToken cancellation);
}
