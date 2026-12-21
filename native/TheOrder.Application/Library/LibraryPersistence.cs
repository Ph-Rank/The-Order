namespace TheOrder.Application;

public readonly record struct LibraryContents(ImmutableArray<LibraryEntry> Entries, ImmutableArray<ShelfFolder> Folders);

public interface ILibraryCodec
{
    // Row-only calls serve legacy consumers and projections. Whole-library writers must round-trip contents.
    // Decode detached inputs without changing the writer's verified generation.
    ImmutableArray<LibraryEntry> Decode(ReadOnlyMemory<byte> document);

    byte[] Encode(ImmutableArray<LibraryEntry> entries, string exportedAt);

    LibraryContents DecodeContents(ReadOnlyMemory<byte> document) => new(Decode(document), []);

    byte[] EncodeContents(LibraryContents contents, string exportedAt) => contents.Folders.IsDefaultOrEmpty
        ? Encode(contents.Entries, exportedAt)
        : throw new InvalidDataException(UiText.Get("此书架格式不支持文件夹。"));

    string? PreparedDigest => null;

    LibraryDocument Inspect(ReadOnlyMemory<byte> document, string exportedAt);

    (ImmutableArray<LibraryEntry> Entries,
        byte[] Document) PrepareWrite(ImmutableArray<LibraryEntry> entries, string stamp, bool portable = false,
            ImmutableArray<ShelfFolder> folders = default)
    {
        var validated = Decode(EncodeContents(new(entries, folders), stamp));
        return (validated, EncodeContents(new(validated, folders), stamp));
    }

    bool ProtectsName(LibraryEntry entry);

    string InstallationKey(string path);

    WorkMetadata NormalizeWork(WorkMetadata work);
}

// A persistence implementation owns an exclusive profile lease for its entire lifetime.
public interface ILibraryPersistence : IDisposable
{
    // Load only returns a complete generation. Stored bytes and their
    // recovery provenance must come from the same lease.
    LibrarySnapshot Load(ILibraryCodec codec, Func<string> clock);

    Task<PersistenceReceipt> SaveAsync(ReadOnlyMemory<byte> candidate);
}

public sealed record PersistenceReceipt(string? Warning = null);

public enum LibraryRecovery { Main, Backup, New }

public enum LibraryAccess { InvalidInput, ValidReadOnly, ValidWritable }

public sealed record LibraryDocument(LibraryAccess Access, ImmutableArray<LibraryEntry> Entries,
    byte[]? WritableBytes, string? Reason = null)
{
    public ImmutableArray<ShelfFolder> Folders { get; init; } = [];
}

public sealed class LibraryWriteLimitException()
    : InvalidOperationException(UiText.Get("当前资料可读取，但当前 writer 无法在 32 MiB 契约内安全保存。"));

public sealed class LibraryReadOnlyException(string reason) : InvalidOperationException(reason);
