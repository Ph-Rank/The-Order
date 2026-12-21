using System.Text.Json.Nodes;
using TheOrder.Application;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Performance;
using TheOrder.Platform.Windows;
using Xunit;

namespace TheOrder.Tests;

[Collection("Native profile resource")]
public sealed class ProfileValidationPerformanceTests
{
    [Fact]
    public async Task ReorderedLibraryFieldsAreAcceptedButCannotRepeatAnAlreadyMatchedPrefix()
    {
        using var fixture = new ProfileFixture();
        var codec = new NativeLibraryCodec();
        using var owner = NativeProfileStore.Open(new(NativeProfileKind.Test, fixture.Root), codec);
        using var persistence = owner.CreateLibraryPersistence();
        var canonical = JsonNode.Parse(codec.Encode(Program.Dataset(2), Program.Date))!.AsObject();
        var reordered = new JsonObject();
        foreach (var key in new[] { "format", "games", "version", "exportedAt" })
            reordered[key] = canonical[key]!.DeepClone();
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(reordered);
        await persistence.SaveAsync(bytes);
        var duplicate = System.Text.Encoding.UTF8
            .GetBytes(reordered.ToJsonString()[..^1] + ",\"format\":\"kun-gal-manager\"}");
        var error = await Assert.ThrowsAsync<NativeProfileException>(() => persistence.SaveAsync(duplicate));
        Assert.Contains("DuplicateLibraryField", error.Message);
        Assert.Equal(bytes, owner.ReadComponent("library.json"));
    }

    [Fact]
    public async Task ReadingAnotherBackupDoesNotReplaceTheActiveLibraryGeneration()
    {
        using var fixture = new ProfileFixture();
        var codec = new NativeLibraryCodec();
        using var owner = NativeProfileStore.Open(new(NativeProfileKind.Test, fixture.Root), codec);
        var source = Program.Dataset(8);
        using (var writer = owner.CreateLibraryPersistence())
            await writer.SaveAsync(codec.Encode(source, Program.Date));
        await using var library = TransactionalLibrary.Open(codec,
            owner.CreateLibraryPersistence(), () => "2026-09-01T00:00:00.000Z");
        var current = library.Snapshot.Entries;
        Assert.Null(((ILibraryCodec)codec).PreparedDigest);
        var currentDocument = codec.PrepareWrite(current, Program.Date);
        var certificate = ((ILibraryCodec)codec).PreparedDigest;
        Assert.Equal(Sha256Hex.Bytes(currentDocument.Document), certificate);
        var store = new WindowsLibraryBackupStore(owner.Configuration(false), codec);
        var different = codec.Encode(Program.Dataset(1), Program.Date);
        var saved = await store.SaveSnapshotAsync(different, 1, "自动", default);
        Assert.Equal(different, await store.ReadSnapshotAsync(saved.Record.Id, default));
        _ = await library.ExportPortableAsync();
        Assert.Equal(certificate, ((ILibraryCodec)codec).PreparedDigest);
        var changed = current.SetItem(2, current[2] with { Favorite = !current[2].Favorite });
        var prepared = codec.PrepareWrite(changed, Program.Date);
        Assert.Equal(new NativeLibraryCodec().Encode(changed, Program.Date), prepared.Document);
        for (int i = 0; i < changed.Length; i++)
            if (i != 2) Assert.Same(current[i], prepared.Entries[i]);
    }

    [Fact]
    public async Task PreparedWriteCannotVouchForEditedBytesOrAnOrdinaryDecode()
    {
        using var fixture = new ProfileFixture();
        var codec = new NativeLibraryCodec();
        using var owner = NativeProfileStore.Open(new(NativeProfileKind.Test, fixture.Root), codec);
        using var persistence = owner.CreateLibraryPersistence();
        var entries = codec.Inspect(codec.Encode(Program.Dataset(2), Program.Date), Program.Date).Entries;
        var prepared = codec.PrepareWrite(entries.SetItem(1, entries[1] with { Status = "wish" }), Program.Date);
        var saved = prepared.Document.ToArray();
        await persistence.SaveAsync(saved);

        // The writer accepts a memory buffer, so it must not trust the array identity.
        var offset = prepared.Document.AsSpan().IndexOf("\"exportedAt\""u8);
        Assert.True(offset >= 0);
        prepared.Document[offset + 1] = (byte)'x';
        await Reject();
        Assert.Equal(2, codec.Decode(prepared.Document).Length);
        await Reject();

        async Task Reject()
        {
            var failure = await Assert.ThrowsAsync<NativeProfileException>(() =>
                persistence.SaveAsync(prepared.Document));
            Assert.Equal("UnknownLibraryField", failure.Code);
            Assert.Equal(saved, owner.ReadComponent("library.json"));
        }
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(10000)]
    public async Task FullArrayValidationStillRejectsUnknownNestedFieldAtLastRecord(int count)
    {
        using var fixture = new ProfileFixture();
        var codec = new NativeLibraryCodec();
        using var owner = NativeProfileStore.Open(new(NativeProfileKind.Test, fixture.Root), codec);
        var bytes = codec.Encode(Program.Dataset(1, count), Program.Date);
        using var persistence = owner.CreateLibraryPersistence();
        await persistence.SaveAsync(bytes);
        var root = JsonNode.Parse(bytes)!;
        root["games"]![0]!["sessions"]![count - 1]!["futureField"] = 1;
        var error = await Assert.ThrowsAsync<NativeProfileException>(() =>
            persistence.SaveAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(root)));
        Assert.Contains("UnknownLibraryField", error.Message);
        Assert.Equal(bytes, owner.ReadComponent("library.json"));
    }

    [Fact]
    public async Task NestedArrayLengthAndDuplicateFieldChecksRemainInForce()
    {
        using var fixture = new ProfileFixture();
        using var owner = NativeProfileStore.Open(new(NativeProfileKind.Test, fixture.Root), new NativeLibraryCodec());
        var bytes = new NativeLibraryCodec().Encode(Program.Dataset(2), Program.Date);
        using var persistence = owner.CreateLibraryPersistence();
        await persistence.SaveAsync(bytes);
        var root = JsonNode.Parse(bytes)!;
        root["games"]![0]!["customTags"]!.AsArray().Add("tag 0");
        await Assert.ThrowsAnyAsync<Exception>(() =>
            persistence.SaveAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(root)));
        var duplicate = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(bytes)
            .Replace("\"notes\":", "\"notes\":\"duplicate\",\"notes\":"));
        await Assert.ThrowsAnyAsync<Exception>(() => persistence.SaveAsync(duplicate));
        Assert.Equal(bytes, owner.ReadComponent("library.json"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstLoadBindsToTheLeasedGenerationEvenIfTheProfileChangedAfterOpening(bool throughWriter)
    {
        using var fixture = new ProfileFixture();
        var request = new NativeProfileRequest(NativeProfileKind.Test, fixture.Root);
        var codec = new NativeLibraryCodec();
        byte[] Document(string note) => codec.Encode([SessionTestRig.Entry() with { Notes = note }], SessionTestRig.Date);
        using (var seed = NativeProfileStore.Open(request, codec))
        using (var first = seed.CreateLibraryPersistence())
        {
            await first.SaveAsync(Document("earlier"));
            await first.SaveAsync(Document("at open"));
        }

        // Force a fresh codec to inspect the primary and its distinct backup.
        using var store = NativeProfileStore.Open(request, new NativeLibraryCodec());
        if (!throughWriter) store.Restore("library.json");
        using var lease = store.CreateLibraryPersistence();
        if (throughWriter) await lease.SaveAsync(Document("new save"));
        var snapshot = lease.Load(store.LibraryCodec, () => SessionTestRig.Date);
        Assert.Equal(throughWriter ? LibraryRecovery.Main : LibraryRecovery.Backup, snapshot.Recovery);
        Assert.Equal(throughWriter ? "new save" : "earlier", Assert.Single(snapshot.Entries).Notes);
        Assert.Equal(lease.ReadMain(), store.ReadComponent("library.json"));
    }
}
