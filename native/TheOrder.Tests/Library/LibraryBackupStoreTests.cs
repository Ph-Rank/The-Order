using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Infrastructure.Migration;
using TheOrder.Platform.Windows;
using Xunit;
using static TheOrder.Tests.RecognitionBoundaryTests;

namespace TheOrder.Tests;

[Collection("Native profile resource")]
public sealed class LibraryBackupStoreTests
{
    private static readonly NativeLibraryCodec Codec = new();

    private static byte[] Document(string notes = "note") => Codec.Encode([Entry() with { Notes = notes }], Clock);

    private static WindowsLibraryBackupStore Store(NativeProfileStore profile, TimeProvider? clock = null,
        Func<PersistenceStage, Task>? probe = null)
        => new(profile.Configuration(false), Codec, clock, probe);

    private static string DirectoryPath(ProfileFixture fixture) =>
        Path.Combine(fixture.Root, WindowsLibraryBackupStore.DirectoryName);

    private static string SnapshotPath(ProfileFixture fixture, string id) =>
        Path.Combine(DirectoryPath(fixture), id + ".snapshot.json");

    private sealed class ClockProvider : TimeProvider
    {
        public DateTimeOffset Utc = DateTimeOffset.Parse(Clock);

        public override DateTimeOffset GetUtcNow() => Utc;
    }

    private sealed class CountingCodec : ILibraryCodec
    {
        public int Reads, Inspections;

        public ImmutableArray<LibraryEntry> Decode(ReadOnlyMemory<byte> bytes)
        {
            Reads++;
            return Codec.Decode(bytes);
        }

        public byte[] Encode(ImmutableArray<LibraryEntry> entries, string time) => Codec.Encode(entries, time);

        public LibraryDocument Inspect(ReadOnlyMemory<byte> bytes, string time)
        {
            Inspections++;
            return Codec.Inspect(bytes, time);
        }

        public bool ProtectsName(LibraryEntry entry) => Codec.ProtectsName(entry);
        public string InstallationKey(string path) => Codec.InstallationKey(path);
        public WorkMetadata NormalizeWork(WorkMetadata work) => Codec.NormalizeWork(work);
    }

    [Fact]
    public async Task ProfileOpenInspectsDistinctPayloadsAndValidatesIdenticalCopiesOncePerOpen()
    {
        using var fixture = new ProfileFixture();
        var request = new NativeProfileRequest(NativeProfileKind.Test, fixture.Root);
        using (var writer = NativeProfileStore.Open(request, Codec))
        using (var persistence = writer.CreateLibraryPersistence())
            await persistence.SaveAsync(Document());

        var codec = new CountingCodec();
        using (var reader = NativeProfileStore.Open(request, codec))
        {
            Assert.Equal(2, codec.Inspections);
            reader.CheckpointBackups();
        }
        var checkpointInspections = codec.Inspections;
        using (NativeProfileStore.Open(request, codec)) { }
        using (NativeProfileStore.Open(request, codec)) { }
        Assert.Equal(checkpointInspections + 2, codec.Inspections);
    }

    [Fact]
    public async Task RepeatedListingAvoidsDecodingAnUnchangedDocumentAndRestoreStillChecksIt()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var saved = await Store(profile).SaveSnapshotAsync(Document(), 1, "自动", default);
        var codec = new CountingCodec();
        var store = new WindowsLibraryBackupStore(profile.Configuration(false), codec);
        Assert.Equal(saved.Record, Assert.Single((await store.ReadStateAsync(default)).Records));
        Assert.Equal(1, codec.Reads);
        Assert.Equal(saved.Record, Assert.Single((await store.ReadStateAsync(default)).Records));
        Assert.Equal(1, codec.Reads);
        Assert.Equal(Document(), await store.ReadSnapshotAsync(saved.Record.Id, default));
        Assert.Equal(2, codec.Reads);
    }

    [Fact]
    public async Task ExternalBackupIsPortableLibraryOnlyAndCannotOverwriteProfile()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var store = Store(profile);
        var path = Path.Combine(fixture.Parent, "portable.json");
        var bytes = Document();
        File.WriteAllText(Path.Combine(fixture.Root, "synthetic-secret.txt"), "never-export-this");
        await store.WriteExternalAsync(path, bytes, default);
        Assert.Equal(bytes, await store.ReadExternalAsync(path, default));
        Assert.DoesNotContain("never-export-this", File.ReadAllText(path));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.WriteExternalAsync(Path.Combine(fixture.Root, "library.json"), bytes, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.WriteExternalAsync(Path.Combine(fixture.Parent, "library.exe"), bytes, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadExternalAsync("relative.json", default));
        Assert.Equal("never-export-this", File.ReadAllText(Path.Combine(fixture.Root, "synthetic-secret.txt")));
    }

    [Fact]
    public async Task ManagerExportChecksBothThePayloadAndTheExternalTarget()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var store = Store(profile);
        var zip = await ManagerArchiveWriter.CreateAsync("playnite", [Entry()], default);
        var output = Path.Combine(fixture.Parent, "portable.zip");
        await store.WriteManagerExportAsync(output, zip, default);
        Assert.Equal(zip.Archive.ToArray(), File.ReadAllBytes(output));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.WriteManagerExportAsync(Path.Combine(fixture.Root, "inside.zip"), zip, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.WriteManagerExportAsync(output + ".json", zip, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.WriteManagerExportAsync(output, zip with { Archive = Document() }, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.WriteExternalAsync(output, Document(), default));
        Assert.Equal(zip.Archive.ToArray(), File.ReadAllBytes(output));
    }

    [Fact]
    public async Task RotationKeepsTenRecentVerifiedSnapshotsAndNeverDeletesUnownedFiles()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var clock = new ClockProvider();
        var store = Store(profile, clock);
        string? first = null, newest = null;
        for (var i = 0; i < 14; i++)
        {
            clock.Utc = clock.Utc.AddHours(1);
            var result = await store.SaveSnapshotAsync(Document("note-" + i), 1, i == 12 ? "恢复前" : "自动", default);
            first ??= result.Record.Id;
            newest = result.Record.Id;
            File.WriteAllText(Path.Combine(DirectoryPath(fixture), "unowned.txt"), "preserve");
        }
        var state = await store.ReadStateAsync(default);
        Assert.Equal(10, state.Records.Length);
        Assert.Equal(newest, state.Records[0].Id);
        Assert.DoesNotContain(state.Records, r => r.Id == first);
        Assert.Equal("note-13", Codec.Decode(await store.ReadSnapshotAsync(newest!, default))[0].Notes);
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(DirectoryPath(fixture), "unowned.txt")));
        Assert.Contains(state.Records, r => r.Reason == "恢复前");
    }

    [Theory]
    [InlineData("Version")]
    [InlineData("ProfileId")]
    [InlineData("Checksum")]
    [InlineData("Document")]
    [InlineData("FutureField")]
    [InlineData("Duplicate")]
    public async Task CorruptOrForeignSnapshotStopsMaintenanceWithoutOverwritingIt(string field)
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var store = Store(profile);
        var saved = await store.SaveSnapshotAsync(Document(), 1, "自动", default);
        var path = SnapshotPath(fixture, saved.Record.Id);
        var json = JsonNode.Parse(File.ReadAllBytes(path))!;
        switch (field)
        {
            case "Duplicate": break;
            case "Version":
                json[field] = 2;
                break;
            case "ProfileId":
                json[field] = Guid.NewGuid().ToString();
                break;
            case "Document":
                json[field] = null;
                break;
            default:
                json[field] = "invalid";
                break;
        }
        var bytes = field == "Duplicate" ? Encoding.UTF8.GetBytes(json.ToJsonString().Insert(1, "\"Version\":1,"))
            : JsonSerializer.SerializeToUtf8Bytes(json);
        File.WriteAllBytes(path, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadStateAsync(default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.SaveSnapshotAsync(Document("new"), 1, "自动", default));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(DirectoryPath(fixture), "*.snapshot.json"));
    }

    [Fact]
    public async Task RepeatedListingChecksAllEnvelopeBytesEvenWhenSizeAndTimestampMatch()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var store = Store(profile);
        var saved = await store.SaveSnapshotAsync(Document(), 1, "自动", default);
        Assert.Equal(saved.Record, Assert.Single((await store.ReadStateAsync(default)).Records));
        var path = SnapshotPath(fixture, saved.Record.Id);
        var original = File.ReadAllBytes(path);
        var stamp = File.GetLastWriteTimeUtc(path);
        var rewritten = original.ToArray();
        var start = rewritten.AsSpan().IndexOf(Encoding.UTF8.GetBytes(saved.Record.Digest));
        Assert.True(start >= 0);
        rewritten[start] = rewritten[start] == (byte)'0' ? (byte)'1' : (byte)'0';
        File.WriteAllBytes(path, rewritten);
        File.SetLastWriteTimeUtc(path, stamp);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadStateAsync(default));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadSnapshotAsync(saved.Record.Id, default));
        File.WriteAllBytes(path, original);
        File.SetLastWriteTimeUtc(path, stamp);
        Assert.Equal(saved.Record, Assert.Single((await store.ReadStateAsync(default)).Records));
        Assert.Equal(Document(), await store.ReadSnapshotAsync(saved.Record.Id, default));
    }

    [Fact]
    public async Task UnsupportedPreferencesAndUnknownSnapshotNameAreNeverSilentlyReplaced()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var store = Store(profile);
        await store.SaveSettingsAsync(new(false), default);
        var path = Path.Combine(DirectoryPath(fixture), "settings.json");
        var json = JsonNode.Parse(File.ReadAllBytes(path))!;
        json["Version"] = 2;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(json);
        File.WriteAllBytes(path, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveSettingsAsync(new(true), default));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        File.Delete(path);
        File.WriteAllText(Path.Combine(DirectoryPath(fixture), "foreign.snapshot.json"), "preserve");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveSnapshotAsync(Document(), 1, "自动", default));
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(DirectoryPath(fixture), "foreign.snapshot.json")));
    }

    [Fact]
    public async Task FailedAtomicWritePreservesOldExportAndEarlierCheckpoint()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        bool fail = false;
        var store = Store(profile, probe: stage => stage == PersistenceStage.BeforeReplace && fail
            ? Task.FromException(new IOException("synthetic replace failure"))
            : Task.CompletedTask);
        var old = await store.SaveSnapshotAsync(Document(), 1, "自动", default);
        var path = Path.Combine(fixture.Parent, "export.json");
        await store.WriteExternalAsync(path, Document(), default);
        var original = File.ReadAllBytes(path);
        fail = true;
        await Assert.ThrowsAsync<IOException>(() => store.WriteExternalAsync(path, Document("new"), default));
        await Assert.ThrowsAsync<IOException>(() => store.SaveSnapshotAsync(Document("new"), 1, "自动", default));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(old.Record.Id, Assert.Single((await store.ReadStateAsync(default)).Records).Id);
    }

    [Fact]
    public async Task OversizedAndCancelledReadsOrWritesDoNotCreatePartialExports()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var store = Store(profile);
        var path = Path.Combine(fixture.Parent, "large.json");
        using (var file = File.Create(path))
            file.SetLength(WindowsLibraryBackupStore.MaximumDocumentBytes + 1L);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadExternalAsync(path, default));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var output = Path.Combine(fixture.Parent, "cancelled.json");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.WriteExternalAsync(output, Document(), cancellation.Token));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task NativeReopenAndBackupKeepAnEmptyFolderWithoutAPlaceholderGame()
    {
        using var fixture = new ProfileFixture();
        var request = new NativeProfileRequest(NativeProfileKind.Test, fixture.Root);
        using (var profile = NativeProfileStore.Open(request, Codec))
        {
            await using var client = new OfflineLibraryClient(ct =>
                NativeProfileStore.OpenLibraryAsync(Codec, profile.Configuration(), ct), new LegacyClientTextRules());
            await client.LoadAsync(default);
            Assert.True((await client.EditFoldersAsync(client.CurrentSnapshot!,
                new ShelfFolderEdit.Create("Empty", []), default)).IsCommitted);
            var store = Store(profile);
            var service = new LibraryBackupService(client, store);
            var saved = await service.AutomaticAsync(true, default);
            Assert.NotNull(saved);
            Assert.Equal(0, saved.Record.Entries);
            var bytes = await store.ReadSnapshotAsync(saved.Record.Id, default);
            Assert.Equal("Empty", Assert.Single(Codec.DecodeContents(bytes).Folders).Name);
            Assert.Null(await service.AutomaticAsync(true, default));
        }
        using var reopened = NativeProfileStore.Open(request, Codec);
        using var writer = reopened.CreateLibraryPersistence();
        var snapshot = writer.Load(Codec, () => SessionTestRig.Date);
        Assert.Equal("Empty", Assert.Single(snapshot.Folders).Name);
        Assert.Empty(snapshot.Entries);
    }

    [Fact]
    public async Task AutomaticBackupsRespectOptOutIntervalAndCanonicalContentThenSaveBeforeRestore()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        await using var client = new OfflineLibraryClient(ct =>
            NativeProfileStore.OpenLibraryAsync(Codec, profile.Configuration(), ct), new LegacyClientTextRules());
        await client.LoadAsync(default);
        var library = client.Required();
        var clock = new ClockProvider();
        var store = Store(profile, clock);
        var service = new LibraryBackupService(client, store, clock);
        Assert.Null(await service.AutomaticAsync(false, default)); // Fresh empty bookshelf.
        await library.ImportAsync(Document("original"));
        var first = await service.AutomaticAsync(false, default);
        Assert.NotNull(first);
        clock.Utc = clock.Utc.AddMinutes(1);
        await library.UpdateAsync("a", new() { Notes = "later" });
        Assert.Null(await service.AutomaticAsync(false, default));
        var last = await service.AutomaticAsync(true, default);
        Assert.NotNull(last);
        Assert.Equal("later", Codec.Decode(await store.ReadSnapshotAsync(last!.Record.Id, default))[0].Notes);
        clock.Utc = clock.Utc.AddHours(2);
        Assert.Null(await service.AutomaticAsync(false, default));
        await service.SaveSettingsAsync(false, default);
        await library.UpdateAsync("a", new() { Notes = "final" });
        Assert.Null(await service.AutomaticAsync(true, default));
        var preview = await service.PreviewAsync(first!.Record.Id, true, LibraryRestoreMode.ReplaceLibrary, default);
        Assert.True((await service.RestoreAsync(preview, default)).IsCommitted);
        Assert.Equal("original", client.CurrentSnapshot!.Entries[0].Notes);
        var before = (await store.ReadStateAsync(default)).Records.Single(r => r.Reason == "恢复前");
        Assert.Equal("final", Codec.Decode(await store.ReadSnapshotAsync(before.Id, default))[0].Notes);
        Assert.False((await store.ReadStateAsync(default)).Settings.Automatic);
    }

    [Fact]
    public void DigestIgnoresExportTimestampButIncludesPersonalNotesAndEmbeddedCover()
    {
        var entry = Entry();
        var a = Codec.Encode([entry], Clock);
        var b = Codec.Encode([entry], "2026-10-12T00:00:00.000Z");
        Assert.Equal(LibraryBackupService.ContentDigest(Codec, a), LibraryBackupService.ContentDigest(Codec, b));
        Assert.NotEqual(LibraryBackupService.ContentDigest(Codec, a),
            LibraryBackupService.ContentDigest(Codec, Document("changed")));
    }
}
