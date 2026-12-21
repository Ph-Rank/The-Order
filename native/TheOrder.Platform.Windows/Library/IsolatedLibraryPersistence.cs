namespace TheOrder.Platform.Windows;

public enum PersistenceStage
{
    BeforeBackup,
    BeforeTempWrite,
    DuringTempWrite,
    AfterTempWrite,
    BeforeReplace,
    Replace,
    AfterReplace
}

public enum PersistenceTarget { Backup, Main }

public interface IPersistenceProbe
{
    Task ReachAsync(PersistenceTarget target, PersistenceStage stage);
}

// Synthetic profiles only. No UI registration and no implicit environment/profile fallback.
public sealed class IsolatedLibraryPersistence : RawLibraryPersistence
{
    private readonly string root;
    private readonly IPersistenceProbe? probe;
    private readonly List<IDisposable> leases = [];
    private bool disposed;

    public IsolatedLibraryPersistence(string explicitDirectory, IPersistenceProbe? probe = null)
    {
        root = IsolatedLibrarySource.ValidateDirectory(explicitDirectory);
        this.probe = probe;
        try
        {
            // Pin the directory chain against rename/junction substitution for the lease lifetime.
            leases.Add(WindowsPathPins.DirectoryChain(root));
            IsolatedLibrarySource.ValidateDirectory(root);
            leases.Add(WindowsFilesystemIdentity.OpenChecked(Path.Combine(root, IsolatedLibrarySource.MarkerName)));
            var lockPath = Path.Combine(root, ".the-order-writer.lock");
            // OpenOrCreate does not truncate an existing file. Check links before opening and hold
            // exclusive sharing afterwards. No data bytes are ever written to this lock file.
            CheckExisting(lockPath);
            leases.Add(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    protected override byte[]? ReadMain() => Read(ProfileComponents.Library);
    protected override byte[]? ReadBackup() => Read(ProfileComponents.Library + ".bak");

    private byte[]? Read(string name)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            using var stream = WindowsFilesystemIdentity.OpenChecked(Path.Combine(root, name));
            var length = stream.Length;
            if (length > 32 * 1024 * 1024) throw new InvalidDataException(UiText.Get("游戏库超过 32 MiB。"));
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new IOException("读取过程中书架文件已变化。");
            return bytes;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public override async Task<PersistenceReceipt> SaveAsync(ReadOnlyMemory<byte> candidate)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        IsolatedLibrarySource.ValidateDirectory(root);
        if (Previous.IsEmpty)
            throw new InvalidOperationException("Missing verified backup baseline.");
        await Reach(PersistenceTarget.Backup, PersistenceStage.BeforeBackup).ConfigureAwait(false);
        var backup = await WriteAtomic(ProfileComponents.Library + ".bak", Previous, PersistenceTarget.Backup).ConfigureAwait(false);
        var main = await WriteAtomic(ProfileComponents.Library, candidate, PersistenceTarget.Main).ConfigureAwait(false);
        Previous = candidate;
        return new(main.Warning ?? backup.Warning);
    }

    private Task<PersistenceReceipt> WriteAtomic(string name, ReadOnlyMemory<byte> bytes, PersistenceTarget kind)
        => WindowsAtomicFile.WriteAsync(Path.Combine(root, name), bytes, stage => Reach(kind, stage));

    private Task Reach(PersistenceTarget target, PersistenceStage stage) => probe?.ReachAsync(target, stage) ??
        Task.CompletedTask;

    private static void CheckExisting(string path)
    {
        try
        {
            using var checkedFile = WindowsFilesystemIdentity.OpenChecked(path);
        }
        catch (FileNotFoundException) { }
    }

    public override void Dispose()
    {
        if (disposed) return;
        disposed = true;
        for (var i = leases.Count - 1; i >= 0; i--) leases[i].Dispose();
    }
}
