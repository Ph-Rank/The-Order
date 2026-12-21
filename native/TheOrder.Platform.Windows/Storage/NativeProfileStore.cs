using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TheOrder.Domain;
using static TheOrder.Platform.Windows.ProfileComponents;

namespace TheOrder.Platform.Windows;

public enum BootstrapPoint
{
    BeforeRoot, DirectoryCreated, BeforeManifest, ManifestTempWritten, BeforeManifestReplace,
    LibraryWriting, LibraryCreated, SettingsWriting, BeforeReady, ReadyPublished, BeforeReopen
}

public interface IBootstrapProbe { void Reach(BootstrapPoint point); }

public sealed record NativeProfileManifest(int Version, Guid ProfileId, Guid StoreId, NativeProfileKind ProfileKind,
    int StoreFormatVersion, int CreatedByWriterVersion, int MinimumWriterVersion, string[] RequiredCapabilities,
    string PhysicalRoot, string State);

// Application-owned profile lease. Library and companion adapters borrow, never independently open another writer.
public sealed partial class NativeProfileStore : IDisposable
{
    public const string ManifestName = "native-profile.json";
    public const string BootstrapName = "native-bootstrap.json";
    public const int WriterVersion = 1;
    private static readonly string[] Capabilities = ["native-profile-v1", "native-session-v1"];
    private static readonly JsonSerializerOptions JsonOptions = new(ProfileJson.Strict)
    { AllowDuplicateProperties = false, Converters = { new JsonStringEnumConverter() } };

    private sealed record Component(int Version, Guid ProfileId, Guid StoreId, string Name,
        bool RestoredFromBackup, byte[] Data);

    private readonly NativeProfileRequest request;

    public ILibraryCodec LibraryCodec { get; }
    private readonly IPersistenceProbe? persistenceProbe;
    private readonly List<IDisposable> held = [];
    private readonly object gate = new();
    private bool disposed, libraryOwned;

    public string Root { get; }
    public NativeProfileManifest Manifest { get; private set; } = null!;

    public NativeConfiguration Configuration(bool diagnostics = false) => new(Root, diagnostics, this);

    private NativeProfileStore(NativeProfileRequest request, ILibraryCodec codec, IPersistenceProbe? persistenceProbe)
    {
        this.request = request;
        LibraryCodec = codec;
        this.persistenceProbe = persistenceProbe;
        Root = NativeProfilePaths.Validate(request);
    }

    public static NativeProfileStore Open(NativeProfileRequest request, ILibraryCodec codec,
        IBootstrapProbe? probe = null, IPersistenceProbe? persistenceProbe = null)
    {
        var store = new NativeProfileStore(request, codec, persistenceProbe);
        try
        {
            store.Initialize(probe);
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    public static Task<TransactionalLibrary> OpenLibraryAsync(ILibraryCodec codec, NativeConfiguration configuration,
        CancellationToken cancellation) => Task.Run(() =>
    {
        ILibraryPersistence persistence = configuration.Profile is { } profile
            ? profile.CreateLibraryPersistence()
            : new IsolatedLibraryPersistence(configuration.DataDirectory!);
        var library = TransactionalLibrary.Open(codec, persistence);
        if (cancellation.IsCancellationRequested)
        {
            library.Dispose();
            cancellation.ThrowIfCancellationRequested();
        }
        return library;
    }, cancellation);

    internal static LibraryDocument ReadMigrationTestPreview(NativeProfileRequest request, ILibraryCodec codec)
    {
        if (request.Kind != NativeProfileKind.Test || request.ExplicitProductionAuthorization)
            throw new NativeProfileException("MigrationTestOnly");
        using var store = new NativeProfileStore(request, codec, null);
        store.held.Add(WindowsPathPins.DirectoryChain(store.Root));
        // No Initialize, lease creation, recovery, settings access, backup or filesystem write.
        store.Manifest = store.ParseManifest(store.ReadFile(ManifestName) ??
            throw new NativeProfileException("MissingManifest"), "Ready", store.PhysicalIdentity());
        if (store.Manifest.ProfileKind != NativeProfileKind.Test)
            throw new NativeProfileException("MigrationTestOnly");
        var bytes = store.ReadCore(Library, false);
        store.ValidatePayload(Library, bytes);
        return codec.Inspect(bytes, InitialStamp);
    }

    private void Initialize(IBootstrapProbe? probe)
    {
        probe?.Reach(BootstrapPoint.BeforeRoot);
        held.Add(NativeProfilePaths.CreateAndPinRoot(request));
        NativeProfilePaths.Validate(request);
        var lease = Path.Combine(Root, ".the-order-writer.lock");
        WindowsAtomicFile.CheckExisting(lease);
        held.Add(new FileStream(lease, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        probe?.Reach(BootstrapPoint.DirectoryCreated);
        var physical = PhysicalIdentity();
        var ready = ReadFile(ManifestName);
        if (ready is not null)
        {
            Manifest = ParseManifest(ready, "Ready", physical);
            var anchor = ParseManifest(ReadFile(BootstrapName) ?? throw new NativeProfileException("RecoveryRequired"),
                "Initializing", physical);
            SameIdentity(anchor, Manifest);
        }
        else
        {
            Bootstrap(physical, probe);
        }

        // Pin immutable identity manifests against replacement for the whole writer lifetime.
        held.Add(WindowsFilesystemIdentity.OpenChecked(Path.Combine(Root, BootstrapName)));
        held.Add(WindowsFilesystemIdentity.OpenChecked(Path.Combine(Root, ManifestName)));
        probe?.Reach(BootstrapPoint.BeforeReopen);
        ValidateAccess();
        foreach (var name in ProfileComponents.All)
        {
            var backup = EnsureBackupCompatible(name);
            try
            {
                var bytes = ReadCore(name, false);
                // Both envelopes were independently checked. Equal bytes under the same name need one validation.
                if (backup is null || !bytes.AsSpan().SequenceEqual(backup))
                    ValidatePayload(name, bytes);
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                // Recovery is explicit; missing/corrupt main must have a valid same-store backup.
                ValidatePayload(name, ReadCore(name, true));
            }
        }
    }

    private void Bootstrap(string physical, IBootstrapProbe? probe)
    {
        if (ReadFile(BootstrapName) is { } anchor)
            Manifest = ParseManifest(anchor, "Initializing", physical);
        else
            CreateAnchor(physical, probe);

        var initial = new List<(string Name, byte[] Data)>();
        foreach (string name in ProfileComponents.All)
            initial.Add((name, InitialValue(name, LibraryCodec)));

        // Inspect every existing companion before filling any hole. A lost
        // Ready manifest must not let a directory with user data be adopted.
        foreach (var (name, data) in initial)
        {
            HasInitialValue(name, name + ".bak", data);
            HasInitialValue(name, name, data);
        }
        foreach (var (name, data) in initial)
        {
            var encoded = Wrap(name, data);
            foreach (var file in new[] { name + ".bak", name })
            {
                // Recheck immediately before writing a missing file.
                if (HasInitialValue(name, file, data)) continue;
                WriteFile(file, encoded, stage =>
                {
                    if (stage == PersistenceStage.DuringTempWrite)
                        probe?.Reach(name == Library ? BootstrapPoint.LibraryWriting : BootstrapPoint.SettingsWriting);
                    return Task.CompletedTask;
                });
            }
            if (name == Library) probe?.Reach(BootstrapPoint.LibraryCreated);
        }
        probe?.Reach(BootstrapPoint.BeforeReady);
        Manifest = Manifest with { State = "Ready" };
        WriteFile(ManifestName, Serialize(Manifest));
        probe?.Reach(BootstrapPoint.ReadyPublished);
    }

    private bool HasInitialValue(string name, string file, byte[] initial)
    {
        if (ReadFile(file) is not { } prior) return false;
        if (!Unwrap(name, prior).AsSpan().SequenceEqual(initial))
            throw new NativeProfileException("PartialBootstrapHasUserData");
        return true;
    }

    private void CreateAnchor(string physical, IBootstrapProbe? probe)
    {
        if (request.ExpectedProfileId is not null || request.ExpectedStoreId is not null)
            throw new NativeProfileException("ExpectedProfileMissing");
        // Only our interrupted temp files/lease may exist. Never adopt an arbitrary library.
        var files = Directory.EnumerateFileSystemEntries(Root).Take(1025).ToArray();
        if (files.Length > 1024)
            throw new NativeProfileException("UnmanagedProfileRequiresExplicitImport");
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (name != ".the-order-writer.lock" && !IsBootstrapTemp(name))
                throw new NativeProfileException("UnmanagedProfileRequiresExplicitImport");
        }
        var profileId = StableId("profile|" + physical);
        Manifest = new(1, profileId, StableId("store|" + physical), request.Kind, 1, 1, 1,
            [.. Capabilities], physical, "Initializing");
        probe?.Reach(BootstrapPoint.BeforeManifest);
        WriteFile(BootstrapName, Serialize(Manifest), stage =>
        {
            if (stage == PersistenceStage.AfterTempWrite)
                probe?.Reach(BootstrapPoint.ManifestTempWritten);
            if (stage == PersistenceStage.BeforeReplace)
                probe?.Reach(BootstrapPoint.BeforeManifestReplace);
            return Task.CompletedTask;
        });
    }

    private static bool IsBootstrapTemp(string name)
    {
        if (!name.EndsWith(".tmp", StringComparison.Ordinal) ||
            !name.StartsWith(BootstrapName + ".", StringComparison.Ordinal))
            return false;
        return Guid.TryParseExact(name[(BootstrapName.Length + 1)..^4], "N", out _);
    }

    private string PhysicalIdentity()
    {
        var identity = new WindowsFilesystemIdentity().Inspect(Root).Observation?.Identity ??
            throw new NativeProfileException("ProfileIdentityUnavailable");
        return Sha256Hex.Utf8(identity + "|" + Directory.GetCreationTimeUtc(Root).Ticks);
    }

    private static Guid StableId(string text) => new(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));

    private NativeProfileManifest ParseManifest(byte[] bytes, string state, string physical)
    {
        NativeProfileManifest value;
        try
        {
            value = Deserialize<NativeProfileManifest>(bytes, "InvalidManifest");
        }
        catch (InvalidDataException)
        {
            throw new NativeProfileException("InvalidManifest");
        }
        if (value.Version != 1 || value.StoreFormatVersion != 1 || value.MinimumWriterVersion is < 1 or > WriterVersion
            || value.CreatedByWriterVersion < 1 || value.RequiredCapabilities is null
            || !value.RequiredCapabilities.Order().SequenceEqual(Capabilities.Order()))
            throw new NativeProfileException("UnsupportedStoreVersionOrCapability");
        if (value.ProfileId == Guid.Empty || value.StoreId == Guid.Empty || value.ProfileKind != request.Kind ||
            value.PhysicalRoot != physical
            || value.State != state || request.ExpectedProfileId is { } p && p != value.ProfileId ||
            request.ExpectedStoreId is { } s && s != value.StoreId)
            throw new NativeProfileException("ProfileIdentityMismatch");
        return value;
    }

    private static void SameIdentity(NativeProfileManifest a, NativeProfileManifest b)
    {
        if (a with { State = b.State, RequiredCapabilities = b.RequiredCapabilities } != b
            || !a.RequiredCapabilities.AsSpan().SequenceEqual(b.RequiredCapabilities))
            throw new NativeProfileException("ProfileIdentityMismatch");
    }

    public void ValidateAccess()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            NativeProfilePaths.Validate(request);
            var current = ParseManifest(ReadFile(ManifestName) ?? throw new NativeProfileException("MissingManifest"),
                "Ready", Manifest.PhysicalRoot);
            SameIdentity(Manifest, current);
        }
    }

    private byte[] Wrap(string name, byte[] bytes, bool restored = false) =>
        Serialize(new Component(1, Manifest.ProfileId, Manifest.StoreId, name, restored, bytes));

    private byte[] Unwrap(string name, byte[] bytes) => ReadEnvelope(name, bytes).Data;

    private Component ReadEnvelope(string name, byte[] bytes)
    {
        var value = Deserialize<Component>(bytes, "UnsupportedComponentSchema");
        if (value.Version != 1 || value.ProfileId != Manifest.ProfileId || value.StoreId != Manifest.StoreId ||
            value.Name != name)
            throw new NativeProfileException("ComponentIdentityOrVersionMismatch");
        if (value.Data is null) throw new InvalidDataException("Missing component payload");
        return value;
    }

    private byte[] ReadCore(string name, bool backup)
    {
        var bytes = ReadFile(name + (backup ? ".bak" : "")) ??
            throw new FileNotFoundException("Native component missing");
        return Unwrap(name, bytes);
    }

    // Payloads can be read as main, backup and prospective backup during one transaction.
    // Never share a verdict across schemas, bypass envelope ownership or cache failed reads.
    private readonly HashSet<(string Name, string Digest)> validated = [];

    // Keep just the canonical rows validated during bootstrap until the first
    // writer borrows them. A different main, codec or timestamp budget forces
    // a normal inspection. No parsed backup or envelope grants a write lease.
    private (string Digest, LibraryContents Contents)? openingLibrary;

    private string? ValidatePayload(string name, byte[] bytes)
    {
        if (name is not (Library or Preferences or Recognition)) return null;
        var key = (name, Digest: Sha256Hex.Bytes(bytes));
        if (validated.Contains(key)) return key.Digest;
        if (name == Library && LibraryCodec.PreparedDigest != key.Digest)
        {
            var contents = ValidateLibrary(bytes, key.Digest, LibraryCodec);
            if (!libraryOwned && !contents.Entries.IsDefault) openingLibrary = (key.Digest, contents);
        }
        else if (name == Preferences)
            IsolatedUiPreferencesStore.Decode(bytes);
        else if (name == Recognition)
            ValidateReviews(bytes);
        if (validated.Count >= 32) validated.Clear();
        validated.Add(key);
        return key.Digest;
    }

    public byte[]? ReadComponent(string name)
    {
        lock (gate)
        {
            ValidateName(name);
            ValidateAccess();
            var bytes = ReadCore(name, false);
            ValidatePayload(name, bytes);
            return bytes.Length == 0 ? null : bytes;
        }
    }

    public void WriteComponent(string name, ReadOnlyMemory<byte> bytes)
    {
        lock (gate)
        {
            ValidateName(name);
            ValidateAccess();
            if (name == Library) throw new NativeProfileException("LibraryRequiresTransaction");
            var candidate = bytes.ToArray();
            ValidatePayload(name, candidate);
            var previous = ReadCore(name, false);
            ValidatePayload(name, previous);
            // Forgetting a key must also retire the recoverable encrypted copy.
            // Clear the backup first: if the main write fails, the original still works.
            var backup = name == OnlineKey && candidate.Length == 0 ? candidate : previous;
            SaveCore(name, Wrap(name, backup), Wrap(name, candidate));
        }
    }

    public void Restore(string name)
    {
        lock (gate)
        {
            ValidateName(name);
            ValidateAccess();
            if (libraryOwned) throw new NativeProfileException("CloseLibraryBeforeRestore");
            // Never downgrade an incompatible main. Corruption and absence are explicit restore cases.
            try
            {
                ValidatePayload(name, ReadCore(name, false));
            }
            catch (Exception e) when (e is IOException or InvalidDataException) { }
            var backup = ReadCore(name, true);
            ValidatePayload(name, backup);
            WriteFile(name, Wrap(name, backup, name == Library), stage => Reach(PersistenceTarget.Main, stage));
            ValidatePayload(name, ReadCore(name, false));
        }
    }

    public void CheckpointBackups()
    {
        lock (gate)
        {
            ValidateAccess();
            foreach (var name in ProfileComponents.All)
            {
                EnsureBackupCompatible(name);
                var bytes = ReadCore(name, false);
                ValidatePayload(name, bytes);
                WriteFile(name + ".bak", Wrap(name, bytes), stage => Reach(PersistenceTarget.Backup, stage));
            }
        }
    }

    private PersistenceReceipt SaveCore(string name, byte[] backupEnvelope, byte[] candidateEnvelope)
    {
        EnsureBackupCompatible(name);
        Reach(PersistenceTarget.Backup, PersistenceStage.BeforeBackup).GetAwaiter().GetResult();
        var backup = WriteFile(name + ".bak", backupEnvelope, stage => Reach(PersistenceTarget.Backup, stage));
        var main = WriteFile(name, candidateEnvelope, stage => Reach(PersistenceTarget.Main, stage));
        return new(main.Warning ?? backup.Warning);
    }

    private byte[]? EnsureBackupCompatible(string name)
    {
        if (ReadFile(name + ".bak") is not { } bytes) return null;
        try
        {
            var payload = Unwrap(name, bytes);
            ValidatePayload(name, payload);
            return payload;
        }
        catch (InvalidDataException)
        {
            return null;
        } // A valid main can replace a corrupt last-good copy.
        // Unknown versions/fields and foreign identities deliberately escape this catch.
    }

    private Task Reach(PersistenceTarget target, PersistenceStage stage) =>
        persistenceProbe?.ReachAsync(target, stage) ?? Task.CompletedTask;

    private static void ValidateName(string name)
    {
        if (!ProfileComponents.All.Contains(name))
            throw new NativeProfileException("UnknownComponent");
    }

    private byte[]? ReadFile(string name)
    {
        try
        {
            using var file = WindowsFilesystemIdentity.OpenChecked(Path.Combine(Root, name));
            if (file.Length > 48 * 1024 * 1024) throw new InvalidDataException("Native file too large");
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private PersistenceReceipt WriteFile(string name, ReadOnlyMemory<byte> bytes, Func<PersistenceStage,
        Task>? probe = null)
        => WindowsAtomicFile.WriteAsync(Path.Combine(Root, name), bytes, probe).GetAwaiter().GetResult();

    private static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);

    private static T Deserialize<T>(byte[] bytes, string schemaError)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions) ??
                throw new InvalidDataException("Missing JSON value");
        }
        catch (JsonException e)
        {
            // Unknown fields and duplicates signal incompatibility. Only broken
            // JSON permits component recovery. No second parse on the normal path.
            try
            {
                using var valid = JsonDocument.Parse(bytes);
            }
            catch (JsonException)
            {
                throw new InvalidDataException(UiText.Get("损坏的 native component。"), e);
            }
            try
            {
                using var unique = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false });
            }
            catch (JsonException)
            {
                throw new NativeProfileException("DuplicateJsonField");
            }
            throw new NativeProfileException(schemaError);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (libraryOwned) throw new NativeProfileException("DisposeLibraryBeforeProfile");
            openingLibrary = null;
            disposed = true;
            for (var i = held.Count - 1; i >= 0; i--) held[i].Dispose();
            held.Clear();
        }
    }
}
