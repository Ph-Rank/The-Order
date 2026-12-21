using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TheOrder.Application;
using static TheOrder.Application.IllusoryBodyRelease;
using TheOrder.Infrastructure.Online;
using TheOrder.Platform.Windows;
using Xunit;

namespace TheOrder.Tests;

public sealed class IllusoryBodyPackageTests
{
    private static string Tag => Pinned.Tag;
    private static string Zip => Pinned.Archive;
    private static string AssetUrl =>
        $"https://github.com/{IllusoryBodyRelease.Repository}/releases/download/{Tag}/{Zip}";

    [Fact]
    public void OnlyAnOwnedMatchingPairCanUpgradeTheDedicatedPlayer()
    {
        var owned = new WindowsIllusoryBody.Receipt(Pinned.Previous.ArchiveSha256,
            Pinned.Previous.IdentityArchiveSha256, true, true);
        Assert.Same(Pinned.Previous, owned.Build);
        Assert.NotSame(Pinned.Current, owned.Build);
        Assert.Null((owned with { OwnsRegistration = false }).Build);
        Assert.Null((owned with { IdentitySha256 = Pinned.Current.IdentityArchiveSha256 }).Build);
        Assert.Null((owned with { ArchiveSha256 = Pinned.Current.ArchiveSha256 }).Build);
        var current = owned with
        {
            ArchiveSha256 = Pinned.Current.ArchiveSha256,
            IdentitySha256 = Pinned.Current.IdentityArchiveSha256
        };
        Assert.Same(Pinned.Current, current.Build);
        Assert.NotSame(Pinned.Previous, current.Build);
        Assert.Same(Pinned.Current, (current with { OwnsRegistration = false }).Build);

        var json = JsonSerializer.Serialize(owned);
        Assert.Equal(4, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.Count);
        Assert.Same(Pinned.Previous, JsonSerializer.Deserialize<WindowsIllusoryBody.Receipt>(json)!.Build);
    }

    [Fact]
    public void UpgradeRejectsStandaloneWrongVersionsAndUnexpectedRuntimeLocations()
    {
        var old = Pinned.Previous.PackageFullName;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VNUpscaler.TheOrder", "Runtime");
        var path = Path.Combine(root, Pinned.Previous.IdentityRevision);
        Assert.True(WindowsIllusoryBody.MatchesRuntime(old, path, Pinned.Previous));
        Assert.False(WindowsIllusoryBody.MatchesRuntime(old, path, Pinned.Current));
        Assert.False(WindowsIllusoryBody.MatchesRuntime(old.Replace(".TheOrder", ""), path, Pinned.Previous));
        Assert.False(WindowsIllusoryBody.MatchesRuntime(Pinned.Current.PackageFullName, path, Pinned.Previous));
        Assert.False(WindowsIllusoryBody.MatchesRuntime(old, path + "-copy", Pinned.Previous));
        Assert.False(WindowsIllusoryBody.MatchesRuntime(old, Path.Combine(root, Pinned.Current.IdentityRevision),
            Pinned.Previous));
        Assert.True(Version.Parse(Pinned.Current.PackageVersion) > Version.Parse(Pinned.Previous.PackageVersion));
    }

    [Fact]
    public async Task LegacySettingsOpenAndNewPictureOptionsSurviveRestart()
    {
        using var fixture = new ProfileFixture();
        var previous = new IllusoryBodyPreference(true, IllusoryBodyEffect.CuNNy,
            IllusoryBodyDisplay.Fullscreen, IllusoryBodyGpu.HighPerformance, 60);
        var adjusted = previous with
        {
            Gpu = IllusoryBodyGpu.Automatic,
            GpuDevice = new(1, 0x10de, 0x2d98),
            FrameLimit = 24,
            SavePowerOnStillImages = true
        };
        using (var profile = fixture.Open())
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Version = 1,
                profile.Manifest.ProfileId,
                profile.Manifest.StoreId,
                previous.Enabled,
                previous.Effect,
                previous.Display,
                previous.Gpu,
                previous.FrameLimit
            });
            await File.WriteAllBytesAsync(Path.Combine(fixture.Root, "native-illusory-body-v1.json"), bytes);
            await using var settings = new IllusoryBodyPreferencesStore(profile.Configuration());
            var read = await settings.LoadAsync();
            Assert.False(read.ReadOnly);
            Assert.Equal(previous, read.Preference);
            await settings.SaveAsync(adjusted);
        }
        using var reopened = fixture.Open();
        await using var recovered = new IllusoryBodyPreferencesStore(reopened.Configuration());
        Assert.Equal(adjusted, (await recovered.LoadAsync()).Preference);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FeedRequiresThePinnedStandaloneReleaseAndVerifiesBytes(bool trustedDigest, bool correctOrigin)
    {
        byte[] payload = [1, 2, 3, 4];
        var checksum = trustedDigest ? Pinned.Current.ArchiveSha256 : Convert.ToHexString(SHA256.HashData(payload));
        var metadata = JsonSerializer.Serialize(new
        {
            tag_name = Tag,
            draft = false,
            prerelease = true,
            assets = new[] { new
            {
                name = Zip, state = "uploaded", size = Pinned.ArchiveBytes, digest = "sha256:" + checksum,
                browser_download_url = correctOrigin ? AssetUrl : AssetUrl.Replace("github.com", "example.invalid")
            } }
        });
        using var release = new GitHubUpdateFeed(new HttpClient(new AppUpdateTests.Handler((request, _) =>
        {
            Assert.Null(request.Headers.Authorization);
            if (request.RequestUri!.Host == "api.github.com")
            {
                Assert.Equal($"/repos/{IllusoryBodyRelease.Repository}/releases/tags/{Tag}",
                    request.RequestUri.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(metadata)
                });
            }
            Assert.Equal(AssetUrl, request.RequestUri.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            });
        })));
        IIllusoryBodyFeed feed = release;
        var offer = await feed.FindAsync(CancellationToken.None);
        if (!trustedDigest || !correctOrigin)
        {
            Assert.Null(offer);
            return;
        }
        Assert.NotNull(offer);
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<AppUpdateException>(() =>
            feed.CopyAsync(offer, stream, new Progress<AppUpdateTransfer>(), CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalBundleRequiresPinnedBytesEvenIfTheArchiveChangesAfterDiscovery(bool changed)
    {
        using var profile = new TransactionProfile();
        var path = Path.Combine(profile.Root, "plugin.zip");
        byte[] payload = [1, 2, 3, 4];
        var digest = Convert.ToHexString(SHA256.HashData(payload));
        File.WriteAllBytes(path, payload);
        var feed = new LocalIllusoryBodyFeed(path, digest);
        var offer = await feed.FindAsync(CancellationToken.None);
        Assert.NotNull(offer);
        using var output = new MemoryStream();
        var progress = new Progress<AppUpdateTransfer>();
        if (changed)
        {
            File.WriteAllBytes(path, [4, 3, 2, 1]);
            await Assert.ThrowsAsync<AppUpdateException>(() =>
                feed.CopyAsync(offer, output, progress, CancellationToken.None));
            return;
        }
        await feed.CopyAsync(offer, output, progress, CancellationToken.None);
        Assert.Equal(payload, output.ToArray());
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("package/ui/tool.dll:alternate")]
    [InlineData("package/../outside.txt")]
    [InlineData("package/VnUpscaler.Identity.msix")]
    [InlineData("Register-Player.ps1")]
    [InlineData("package/effects/CON.hlsl")]
    public void RuntimeExtractionRejectsEntriesOutsideThePinnedPackageLayout(string name)
    {
        using var profile = new TransactionProfile();
        var zip = Path.Combine(profile.Root, "plugin.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry(name).Open()))
            writer.Write("fixture");
        Assert.Throws<InvalidDataException>(() =>
            WindowsIllusoryBody.ExtractRuntime(zip, Path.Combine(profile.Root, "runtime"), CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(profile.Root, "outside.txt")));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("untrusted manifest")]
    [InlineData("changed executable")]
    [InlineData("extra executable")]
    [InlineData("desktop companion")]
    public void VerifyRuntimeChecksManifestAndEveryInstalledFile(string change)
    {
        using var profile = new TransactionProfile();
        var runtime = Directory.CreateDirectory(Path.Combine(profile.Root, "runtime")).FullName;
        var engine = Path.Combine(runtime, "VnUpscaler.exe");
        byte[] payload = [1, 2, 3, 4];
        File.WriteAllBytes(engine, payload);
        File.WriteAllBytes(Path.Combine(runtime, "AppxManifest.xml"), payload);
        File.WriteAllBytes(Path.Combine(runtime, "Register-Player.ps1"), payload);
        Directory.CreateDirectory(Path.Combine(runtime, "ui"));
        File.WriteAllBytes(Path.Combine(runtime, "ui", "VnUpscaler.WinUI.exe"), payload);
        var manifest = JsonSerializer.Serialize(new
        {
            version = 1,
            architecture = "Windows x64",
            desktop_ui = "WinUI 3",
            runtime_isolation = change == "desktop companion" ? "desktop companion process" : "Win32 app isolation",
            source_commit = Pinned.SourceRevision,
            files = new Dictionary<string, string>
            {
                ["VnUpscaler.exe"] = Convert.ToHexString(SHA256.HashData(payload)),
                ["AppxManifest.xml"] = Convert.ToHexString(SHA256.HashData(payload)),
                ["Register-Player.ps1"] = Convert.ToHexString(SHA256.HashData(payload)),
                ["ui/VnUpscaler.WinUI.exe"] = Convert.ToHexString(SHA256.HashData(payload))
            }
        });
        var manifestBytes = Encoding.UTF8.GetBytes(manifest);
        File.WriteAllBytes(Path.Combine(runtime, IllusoryBodyRelease.Manifest), manifestBytes);
        var pin = change == "untrusted manifest"
            ? new string('0', 64)
            : Convert.ToHexString(SHA256.HashData(manifestBytes));
        if (change == "changed executable") File.WriteAllBytes(engine, [4, 3, 2, 1]);
        if (change == "extra executable")
            File.WriteAllBytes(Path.Combine(runtime, "sidecar.exe"), payload);
        if (change == "unchanged")
            WindowsIllusoryBody.VerifyRuntime(runtime, pin, CancellationToken.None);
        else
            Assert.Throws<InvalidDataException>(() =>
                WindowsIllusoryBody.VerifyRuntime(runtime, pin, CancellationToken.None));
    }
}
