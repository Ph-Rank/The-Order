using TheOrder.Application;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Platform.Windows;
using Xunit;

namespace TheOrder.Tests;

[Collection("Native profile resource")]
public sealed class ProfileDataReliabilityTests
{
    [Fact]
    public async Task AutomaticRecoveryPreservesTheDamagedNewerGenerationAcrossFailedAttempts()
    {
        using var fixture = new ProfileFixture();
        var main = Path.Combine(fixture.Root, "library.json");
        var codec = NativeProfileTests.Codec;
        using (var profile = fixture.Open())
        using (var library = TransactionalLibrary.Open(codec, profile.CreateLibraryPersistence()))
        {
            await library.ImportAsync(codec.Encode([SessionTestRig.Entry(total: 0, count: 0)], SessionTestRig.Date));
            await library.UpdateAsync("g", new() { Notes = "newer note" });
        }
        var backup = File.ReadAllBytes(main + ".bak");
        var truncated = File.ReadAllBytes(main)[..^1];
        File.WriteAllBytes(main, truncated);
        using (var profile = NativeProfileStore.Open(fixture.Request, codec, persistenceProbe: new RejectMainReplace()))
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.Throws<IOException>(() => profile.CreateLibraryPersistence());
                Assert.Equal(truncated, File.ReadAllBytes(main));
                Assert.Equal(backup, File.ReadAllBytes(main + ".bak"));
                Assert.Equal(truncated,
                    File.ReadAllBytes(Assert.Single(Directory.GetFiles(fixture.Root, "library.json.damaged-*"))));
            }
        }
        using var reopened = fixture.Open();
        using var recovered = TransactionalLibrary.Open(codec, reopened.CreateLibraryPersistence());
        Assert.Equal(LibraryRecovery.Backup, recovered.Snapshot.Recovery);
        Assert.NotEqual("newer note", Assert.Single(recovered.Snapshot.Entries).Notes);
        Assert.Equal(truncated,
            File.ReadAllBytes(Assert.Single(Directory.GetFiles(fixture.Root, "library.json.damaged-*"))));
        Assert.Equal(backup, File.ReadAllBytes(main + ".bak"));
    }

    private sealed class RejectMainReplace : IPersistenceProbe
    {
        public Task ReachAsync(PersistenceTarget target, PersistenceStage stage)
        {
            if (target == PersistenceTarget.Main && stage == PersistenceStage.BeforeReplace)
                throw new IOException("synthetic");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ClearedCatalogCredentialCannotReturnFromItsProfileBackup()
    {
        using var fixture = new ProfileFixture();
        using (var profile = fixture.Open())
        {
            var credentials = new IsolatedCredentialStore(profile.Configuration());
            await credentials.SaveAsync("synthetic-catalog-key", default);
            profile.CheckpointBackups();
        }
        using (var profile = NativeProfileStore.Open(fixture.Request, NativeProfileTests.Codec,
            persistenceProbe: new RejectMainReplace()))
        {
            var credentials = new IsolatedCredentialStore(profile.Configuration());
            await Assert.ThrowsAsync<OnlineException>(() => credentials.ClearAsync(default));
            Assert.Equal("synthetic-catalog-key", await credentials.ReadAsync(default));
        }
        using (var profile = fixture.Open())
        {
            await new IsolatedCredentialStore(profile.Configuration()).ClearAsync(default);
            profile.Restore("native-online-key.dpapi");
        }
        using var reopened = fixture.Open();
        Assert.Null(await new IsolatedCredentialStore(reopened.Configuration()).ReadAsync(default));
    }

    [Fact]
    public async Task ChangedDiskGenerationReturnsConflictAndRetainsBothFiles()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var codec = NativeProfileTests.Codec;
        using (var library = TransactionalLibrary.Open(codec, profile.CreateLibraryPersistence()))
            await library.ImportAsync(codec.Encode([SessionTestRig.Entry(total: 0, count: 0)], SessionTestRig.Date));
        await using var client = new OfflineLibraryClient(ct =>
            NativeProfileStore.OpenLibraryAsync(codec, profile.Configuration(), ct), new LegacyClientTextRules());
        var loaded = await client.LoadAsync(default);
        Assert.Equal(ClientOutcome.Success, loaded.Outcome);
        var main = Path.Combine(fixture.Root, "library.json");
        var backup = File.ReadAllBytes(main + ".bak");
        File.WriteAllBytes(main, backup);
        var result = await client.RemoveEntriesAsync(["g"], default);
        Assert.Equal(ClientOutcome.Conflict, result.Outcome);
        Assert.Single(client.CurrentSnapshot!.Entries);
        Assert.Equal(backup, File.ReadAllBytes(main));
        Assert.Equal(backup, File.ReadAllBytes(main + ".bak"));
    }

    [Fact]
    public async Task UnreadableEncodedPreferenceSizeIsRejectedBeforeRotatingBackup()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        await using var store = new GlobalLaunchDefaultsStore(profile.Configuration());
        await store.SaveAsync(new());
        var previous = new GlobalLaunchDefaults(BackgroundMuteEnabled: true);
        await store.SaveAsync(previous);
        var before = fixture.Hashes();
        var directory = @"C:\" + string.Concat(Enumerable.Repeat(new string('界', 160) + "\\", 140));
        var oversized = previous with { LocaleEmulatorPath = directory + "LEProc.exe" };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(oversized));
        Assert.Equal(before, fixture.Hashes());
        Assert.Equal(previous, (await store.LoadAsync()).Preference);
    }

    [Fact]
    public async Task PlaygroundDistinguishesAbsentDirectoryFromExistingNonDirectory()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var store = new WindowsPlaygroundStore(profile.Configuration());
        Assert.Null(await store.LoadAsync(default));
        var path = Path.Combine(fixture.Root, "playground");
        File.WriteAllText(path, "retained");
        await Assert.ThrowsAsync<IOException>(() => store.LoadAsync(default));
        Assert.Equal("retained", File.ReadAllText(path));
    }
}
