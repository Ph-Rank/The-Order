using TheOrder.Domain;
using static TheOrder.Platform.Windows.ProfileComponents;

namespace TheOrder.Platform.Windows;

public sealed partial class NativeProfileStore
{
    public LibraryWriter CreateLibraryPersistence()
    {
        lock (gate)
        {
            ValidateAccess();
            if (libraryOwned) throw new NativeProfileException("LibraryWriterAlreadyOwned");
            EnsureBackupCompatible(Library);
            byte[]? baseline;
            try
            {
                baseline = ReadFile(Library);
            }
            catch (InvalidDataException)
            {
                // A capacity-invalid main cannot supply a bounded stale-write baseline. Do not borrow
                // or implicitly replace it: validate recovery, then let explicit Restore establish one.
                ValidatePayload(Library, ReadCore(Library, true));
                throw new NativeProfileException("LibraryRecoveryRequired");
            }
            bool fromBackup;
            string? digest;
            try
            {
                var component = ReadEnvelope(Library, baseline ?? throw new FileNotFoundException());
                digest = ValidatePayload(Library, component.Data);
                fromBackup = component.RestoredFromBackup;
            }
            catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
            {
                // Only proven invalid/absent input authorizes recovery, never an access failure.
                // Finish recovery before lending a writable generation to the library.
                var recovered = ReadCore(Library, true);
                ValidatePayload(Library, recovered);
                // A truncated main can contain newer, individually recoverable entries than
                // the last-good generation. Keep its exact envelope before automatic replacement.
                if (baseline is not null) PreserveDamagedLibrary(baseline);
                if (!SameBytes(baseline, ReadFile(Library)))
                    throw new NativeProfileException("LibraryChangedOutsideWriter");
                var restored = Wrap(Library, recovered, true);
                WriteFile(Library, restored, stage => Reach(PersistenceTarget.Main, stage));
                baseline = ReadFile(Library);
                if (!SameBytes(restored, baseline))
                    throw new NativeProfileException("LibraryChangedOutsideWriter");
                digest = ValidatePayload(Library, Unwrap(Library, baseline!));
                fromBackup = true;
            }
            var contents = openingLibrary is { } opening && opening.Digest == digest ? opening.Contents : default;
            openingLibrary = null;
            var borrower = new LibraryWriter(this, baseline!, fromBackup, contents);
            libraryOwned = true; // sole transfer point, under the same gate as restore/dispose/borrow
            return borrower;
        }
    }

    private void PreserveDamagedLibrary(byte[] original)
    {
        var name = Library + ".damaged-" + Sha256Hex.Bytes(original);
        var saved = ReadFile(name);
        if (saved is null)
        {
            WriteFile(name, original);
            saved = ReadFile(name);
        }
        if (!SameBytes(original, saved)) throw new IOException("无法保留损坏的书架原件，恢复已停止。");
    }

    private static bool SameBytes(byte[]? a, byte[]? b) => a is null
        ? b is null
        : b is not null && a.AsSpan().SequenceEqual(b);

    // The owner has already resolved recovery. No backup selection is exposed
    // here: a changed or unreadable main always requires a fresh lease.
    public sealed class LibraryWriter : ILibraryPersistence
    {
        private readonly NativeProfileStore owner;
        private byte[] expectedMain;
        private bool fromBackup;
        private bool closed;
        private LibraryContents openingContents;

        internal LibraryWriter(NativeProfileStore owner, byte[] baseline, bool fromBackup,
            LibraryContents openingContents)
        {
            this.owner = owner;
            expectedMain = baseline;
            this.fromBackup = fromBackup;
            this.openingContents = openingContents;
        }

        private void VerifyMain()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            byte[]? current;
            try
            {
                owner.ValidateAccess();
                current = owner.ReadFile(Library);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new NativeProfileException("LibraryTemporarilyUnavailable");
            }
            if (!SameBytes(expectedMain, current))
                throw new InvalidDataException("LibraryReadGenerationChanged");
        }

        public byte[] ReadMain()
        {
            lock (owner.gate)
            {
                VerifyMain();
                return owner.Unwrap(Library, expectedMain);
            }
        }

        public LibrarySnapshot Load(ILibraryCodec codec, Func<string> clock)
        {
            lock (owner.gate)
            {
                VerifyMain();
                var recovery = fromBackup ? LibraryRecovery.Backup : LibraryRecovery.Main;
                string stamp = clock();
                var contents = openingContents;
                openingContents = default;
                // The usual 24-byte ASCII stamp has the same write cost as
                // the one checked by ValidateLibrary, even at 32 MiB.
                if (!contents.Entries.IsDefault && ReferenceEquals(codec, owner.LibraryCodec)
                    && stamp is { Length: 24 } && stamp.All(c => char.IsAsciiDigit(c) || c is '-' or ':' or 'T' or '.' or 'Z'))
                    return new(contents.Entries, recovery) { Folders = contents.Folders };
                var document = codec.Inspect(owner.Unwrap(Library, expectedMain), stamp);
                if (document.Access == LibraryAccess.InvalidInput)
                    throw new InvalidDataException(document.Reason);
                return new(document.Entries, recovery, document.Access, document.Reason)
                { Folders = document.Folders };
            }
        }

        public Task<PersistenceReceipt> SaveAsync(ReadOnlyMemory<byte> candidate)
        {
            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                owner.ValidateAccess();
                var payload = candidate.ToArray();
                owner.ValidatePayload(Library, payload);
                var actualMain = owner.ReadFile(Library);
                if (!SameBytes(actualMain, expectedMain))
                    throw new NativeProfileException("LibraryChangedOutsideWriter");
                var retainProvenance = fromBackup && owner.LibraryCodec.Decode(payload).Any(e => e.HasOpenSession());
                var envelope = owner.Wrap(Library, payload, retainProvenance);
                // Back up the exact envelope we leased and just compared with disk.
                // A projection supplied by a caller cannot stand in for the previous generation.
                var receipt = owner.SaveCore(Library, expectedMain, envelope);
                openingContents = default;
                expectedMain = envelope;
                fromBackup = retainProvenance;
                return Task.FromResult(receipt);
            }
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (closed) return;
                openingContents = default;
                closed = true;
                owner.libraryOwned = false;
            }
        }
    }
}
