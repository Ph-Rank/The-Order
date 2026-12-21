using System.Collections.Immutable;
using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Infrastructure;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Platform.Windows;
using Xunit;

namespace TheOrder.Tests;

public sealed class ReadingPositionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DamagedOptionalGuideSettingsArePreservedAndDoNotAbortStartup(bool badNote)
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var config = profile.Configuration(true);
        await using var library = new OfflineLibraryClient(ct =>
            NativeProfileStore.OpenLibraryAsync(new NativeLibraryCodec(), config, ct), new LegacyClientTextRules());
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1,
            profile.Manifest.ProfileId,
            profile.Manifest.StoreId,
            Enabled = true,
            VirtualKey = 0x4a,
            CustomShortcut = true,
            Sources = new Dictionary<string, int> { ["g"] = 1 },
            Notes = new Dictionary<string, string?[]> { ["g"] = badNote ? [null] : [] },
            LastChatPages = badNote ? Array.Empty<string?>() : new string?[] { null }
        });
        var path = Path.Combine(fixture.Root, "native-guide-overlay-v1.json");
        File.WriteAllBytes(path, bytes);
        await using (var guide = new WindowsWalkthroughSessions(library, new NoNetwork(), config, new Access()))
        {
            await guide.InitializeAsync();
            Assert.False(guide.CanConfigure);
            Assert.False(guide.Enabled);
            Assert.Equal(0, guide.SourceFor("g"));
        }
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task SwitchingFromChatWithAFullLegacyGuideListMustNotInvalidateAllPreferences(int channel)
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var config = profile.Configuration(true);
        var codec = new NativeLibraryCodec();
        var persistence = profile.CreateLibraryPersistence();
        try
        {
            await persistence.SaveAsync(codec.Encode([SessionTestRig.Entry()], SessionTestRig.Date));
        }
        finally
        {
            (persistence as IDisposable)?.Dispose();
        }
        var path = Path.Combine(fixture.Root, "native-guide-overlay-v1.json");
        var saved = new
        {
            Version = 1,
            profile.Manifest.ProfileId,
            profile.Manifest.StoreId,
            Enabled = true,
            VirtualKey = 0x4a,
            CustomShortcut = true,
            LastPages = Enumerable.Range(0, 512).ToDictionary(i => $"g{i}",
                _ => new OverlayPagePreference(channel, true)),
            LastChatPages = Enumerable.Range(0, 511).Select(i => $"chat{i}").Append("g").ToArray()
        };
        await File.WriteAllBytesAsync(path, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(saved));
        await using var library = new OfflineLibraryClient(ct => NativeProfileStore.OpenLibraryAsync(codec, config, ct),
            new LegacyClientTextRules());
        await library.LoadAsync(default);
        await using (var guide = new WindowsWalkthroughSessions(library, new NoNetwork(), config, new Access()))
        {
            await guide.InitializeAsync();
            Assert.True(guide.CanConfigure);
            Assert.Equal(3, guide.LastOverlayPage("g")?.Channel);
            await guide.ConfigureSourceAsync("g", 1);
            using var savedJson = System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(path));
            Assert.Equal(1, savedJson.RootElement.GetProperty("LastPages").GetProperty("g")
                .GetProperty("Channel").GetInt32());
        }
        await using var reopened = new WindowsWalkthroughSessions(library, new NoNetwork(), config, new Access());
        await reopened.InitializeAsync();
        Assert.True(reopened.CanConfigure);
        Assert.Equal(1, reopened.SourceFor("g"));
        Assert.Equal(1, reopened.LastOverlayPage("g")?.Channel);
        Assert.Equal(channel, reopened.LastOverlayPage("g511")?.Channel);
        Assert.Equal(3, reopened.LastOverlayPage("chat510")?.Channel);
    }

    [Fact]
    public async Task ADelayedPositionWriteDoesNotClobberChangedGuideSettings()
    {
        using var fixture = new ProfileFixture();
        using var profile = fixture.Open();
        var config = profile.Configuration(true);
        var codec = new NativeLibraryCodec();
        var persistence = profile.CreateLibraryPersistence();
        var guidePath = Path.Combine(fixture.Root, "chapter.txt");
        var entry = SessionTestRig.Entry() with { GuidePaths = [guidePath] };
        try
        {
            await persistence.SaveAsync(codec.Encode([entry], SessionTestRig.Date));
        }
        finally
        {
            (persistence as IDisposable)?.Dispose();
        }
        await using var library = new OfflineLibraryClient(ct => NativeProfileStore.OpenLibraryAsync(codec, config, ct),
            new LegacyClientTextRules());
        await library.LoadAsync(default);
        var path = Path.Combine(fixture.Root, "native-guide-overlay-v1.json");
        var replacement = """{"Version":99,"OtherData":true}"""u8.ToArray();
        await using (var guide = new WindowsWalkthroughSessions(library, new NoNetwork(), config, new Access()))
        {
            await guide.InitializeAsync();
            await guide.ConfigureSourceAsync("g", 1);
            guide.RememberReadingPosition("g", 1, guidePath, 1, .5f, 1);
            Assert.NotNull(guide.ReadingPosition("g", 1, guidePath));
            await File.WriteAllBytesAsync(path, replacement);
        }
        Assert.Equal(replacement, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task LastChatPageUsesOptionalFieldSoOlderReadersCanKeepTheirGuideSettings()
    {
        string folder = Path.Combine(Path.GetTempPath(), "TheOrder-chat-page-" + Guid.NewGuid().ToString("N"));
        try
        {
            var codec = new NativeLibraryCodec();
            using var profile = NativeProfileStore.Open(new(NativeProfileKind.Test, folder), codec);
            var persistence = profile.CreateLibraryPersistence();
            try
            {
                await persistence.SaveAsync(codec.Encode([SessionTestRig.Entry()], SessionTestRig.Date));
            }
            finally
            {
                (persistence as IDisposable)?.Dispose();
            }
            string path = Path.Combine(folder, "native-guide-overlay-v1.json");
            await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(new
            {
                Version = 1,
                ProfileId = profile.Manifest.ProfileId,
                StoreId = profile.Manifest.StoreId,
                Enabled = true,
                VirtualKey = 0x4a,
                CustomShortcut = true,
                Sources = new Dictionary<string, int> { ["g"] = 1 },
                LastChatPages = new[] { "g" }
            }));
            var configuration = profile.Configuration(true);
            await using var client = new OfflineLibraryClient(ct =>
                NativeProfileStore.OpenLibraryAsync(codec, configuration, ct), new LegacyClientTextRules());
            await client.LoadAsync(default);
            await using (var first = new WindowsWalkthroughSessions(client, new NoNetwork(),
                configuration, new Access()))
            {
                await first.InitializeAsync();
                Assert.True(first.CanConfigure);
                Assert.Equal(3, first.LastOverlayPage("g")?.Channel);
                await first.ConfigureAsync(true, 0x4a);
            }
            using var json = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.Empty(json.RootElement.GetProperty("LastPages").EnumerateObject());
            Assert.Equal("g", json.RootElement.GetProperty("LastChatPages")[0].GetString());
            await using var restarted = new WindowsWalkthroughSessions(client, new NoNetwork(),
                configuration, new Access());
            await restarted.InitializeAsync();
            Assert.True(restarted.CanConfigure);
            Assert.Equal(1, restarted.SourceFor("g"));
            Assert.Equal(3, restarted.LastOverlayPage("g")?.Channel);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Theory]
    [InlineData(0x6004b)]
    [InlineData(0x77)]
    public async Task CustomShortcutSurvivesRestartAndPreservesReadingPreferences(int shortcut)
    {
        string folder = Path.Combine(Path.GetTempPath(), "TheOrder-custom-shortcut-" + Guid.NewGuid().ToString("N"));
        try
        {
            var codec = new NativeLibraryCodec();
            using var profile = NativeProfileStore.Open(new(NativeProfileKind.Test, folder), codec);
            var persistence = profile.CreateLibraryPersistence();
            try
            {
                await persistence.SaveAsync(codec.Encode([SessionTestRig.Entry()], SessionTestRig.Date));
            }
            finally
            {
                (persistence as IDisposable)?.Dispose();
            }
            var configuration = profile.Configuration(true);
            await using var client = new OfflineLibraryClient(ct =>
                NativeProfileStore.OpenLibraryAsync(codec, configuration, ct), new LegacyClientTextRules());
            await client.LoadAsync(default);
            await using (var first = new WindowsWalkthroughSessions(client, new NoNetwork(),
                configuration, new Access()))
            {
                await first.InitializeAsync();
                await first.ConfigureSourceAsync("g", 1);
                await first.ConfigureAsync(false, shortcut);
            }
            await using var restarted = new WindowsWalkthroughSessions(client, new NoNetwork(),
                configuration, new Access());
            await restarted.InitializeAsync();
            Assert.True(restarted.CanConfigure);
            Assert.False(restarted.Enabled);
            Assert.Equal(shortcut, restarted.VirtualKey);
            Assert.Equal(1, restarted.SourceFor("g"));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    private sealed class NoNetwork : IWalkthroughReader
    {
        public Task<WalkthroughPage> ListAsync(string id, string? cursor, bool nsfw, CancellationToken token) =>
            Task.FromResult(new WalkthroughPage([], null));

        public Task<WalkthroughDocument> ReadAsync(string id, string work, bool nsfw, CancellationToken token) =>
            throw new InvalidOperationException();
    }

    private sealed class Access : INextMoeAccess
    {
        public OnlineAuthContext AuthContext { get; } = new();

        public Task<string?> ReadAsync(CancellationToken token) => Task.FromResult<string?>(null);

        public Task<NextMoeAuthStatus> StatusAsync(CancellationToken token) =>
            Task.FromResult(new NextMoeAuthStatus(NextMoeAccessMode.Anonymous, null, false, []));

        public Task<string> UserTokenAsync(string? scope, CancellationToken token) =>
            throw new OnlineException(OnlineFailure.UserIdentityRequired);

        public Task<bool> RefreshRejectedAsync(string rejected, CancellationToken token) => Task.FromResult(false);
    }

    [Fact]
    public async Task ManualNotesAndReadingPlaceSurviveRestartWithoutDiscoveringOtherFiles()
    {
        string folder = Path.Combine(Path.GetTempPath(), "TheOrder-reading-memory-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string a = Path.Combine(folder, "notes-a.txt"), b = Path.Combine(folder, "notes-b.txt");
        await File.WriteAllTextAsync(a, "说明 A");
        await File.WriteAllTextAsync(b, "说明 B");
        try
        {
            var codec = new NativeLibraryCodec();
            using var profile = NativeProfileStore
                .Open(new(NativeProfileKind.Test, Path.Combine(folder, "profile")), codec);
            var entry = SessionTestRig.Entry() with
            {
                Installations = [],
                PreferredInstallationId = null,
                GuidePaths = [a]
            };
            var persistence = profile.CreateLibraryPersistence();
            try
            {
                await persistence.SaveAsync(codec.Encode([entry], SessionTestRig.Date));
            }
            finally
            {
                (persistence as IDisposable)?.Dispose();
            }
            var configuration = profile.Configuration(true);
            await using var client = new OfflineLibraryClient(ct =>
                NativeProfileStore.OpenLibraryAsync(codec, configuration, ct), new LegacyClientTextRules());
            await client.LoadAsync(default);
            var local = new WindowsLocalReading(new WindowsFilesystemIdentity(), new LocalDocumentParser());
            await File.WriteAllTextAsync(Path.Combine(folder, "profile", "native-guide-overlay-v1.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    Version = 1,
                    ProfileId = profile.Manifest.ProfileId,
                    StoreId = profile.Manifest.StoreId,
                    Enabled = true,
                    VirtualKey = 0x77,
                    NotesVirtualKey = 0x78
                }));
            await using (var first = new WindowsWalkthroughSessions(client, new NoNetwork(),
                configuration, new Access(), localReading: local))
            {
                await first.InitializeAsync();
                Assert.Equal(0x4a, first.VirtualKey);
                Assert.DoesNotContain("Ctrl", first.Message);
                await first.ConfigureNotesAsync("g", [a, b]);
                first.RememberReadingPosition("g", 2, b, 3, .625f, 1.2f, touch: true);
                first.RememberReadingPosition("g", 1, a, 1, .25f, 1, touch: true);
                first.RememberReadingPosition("g", 2, Path.Combine(folder, "unselected.txt"), 5, .5f, 1);
            }
            await using var restarted = new WindowsWalkthroughSessions(client, new NoNetwork(),
                configuration, new Access(), localReading: local);
            await restarted.InitializeAsync();
            var chosen = restarted.LocalFiles("g");
            Assert.Equal([a, b], chosen.Notes.Select(f => f.Path));
            Assert.Equal(b, restarted.LastReadingFile("g", 2, chosen.Notes));
            var memory = restarted.ReadingPosition("g", 2, b);
            Assert.NotNull(memory);
            Assert.Equal(3, memory.Page);
            Assert.Equal(.625f, memory.Progress);
            Assert.Equal(1.2f, memory.Zoom);
            Assert.Null(restarted.ReadingPosition("g", 2, Path.Combine(folder, "unselected.txt")));
            Assert.Null(restarted.ReadingPosition("g", 1, b));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
