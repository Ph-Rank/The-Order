namespace TheOrder.Application;

// Raw Test fixtures can be new or have a corrupt main file. Unlike a native
// profile, there is no identity envelope and no recovery before taking a lease.
public abstract class RawLibraryPersistence : ILibraryPersistence
{
    protected abstract byte[]? ReadMain();
    protected abstract byte[]? ReadBackup();

    protected ReadOnlyMemory<byte> Previous { get; set; }

    public LibrarySnapshot Load(ILibraryCodec codec, Func<string> clock)
    {
        byte[]? main = null, backup = null;
        LibraryDocument? document = null;
        Exception? mainError = null;
        try
        {
            main = ReadMain();
            if (main is not null) document = Read(main);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            mainError = e;
        }
        // Construction/output capability must never be interpreted as input corruption.
        if (document is not null) return Snapshot(document, LibraryRecovery.Main);
        try
        {
            backup = ReadBackup();
            if (backup is not null) document = Read(backup);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(UiText.Get("主文件及备份不可用；原文件已保留。"), e);
        }
        if (document is not null) return Snapshot(document, LibraryRecovery.Backup);
        if (main is not null || mainError is not null)
            throw new InvalidDataException(UiText.Get("主文件不可用且没有有效备份；原文件已保留。"), mainError);
        return Snapshot(new(LibraryAccess.ValidWritable, [], codec.Encode([], clock())), LibraryRecovery.New);

        LibraryDocument Read(byte[] bytes)
        {
            var read = codec.Inspect(bytes, clock());
            return read.Access == LibraryAccess.InvalidInput ? throw new InvalidDataException(read.Reason) : read;
        }

        LibrarySnapshot Snapshot(LibraryDocument document, LibraryRecovery recovery)
        {
            var result = new LibrarySnapshot(document.Entries, recovery, document.Access, document.Reason)
            { Folders = document.Folders };
            if (document.WritableBytes is { } bytes) Previous = bytes;
            return result;
        }
    }

    public abstract Task<PersistenceReceipt> SaveAsync(ReadOnlyMemory<byte> candidate);

    public abstract void Dispose();
}
