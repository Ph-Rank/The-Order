using TheOrder.Application;
using TheOrder.Platform.Windows;
using Xunit;

namespace TheOrder.Tests;

public sealed class ScanEntryEvidenceTests
{
    private static void Place(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "synthetic file; never execute");
    }

    private static BoundedScanner Scanner() => new(new WindowsFilesystemIdentity(), new WindowsScanFilesystem());

    private static LaunchFileDiscovery Picker() => new(new WindowsFilesystemIdentity(), new WindowsScanFilesystem());

    [Fact]
    public async Task CollectionToolDoesNotHideSiblingInstallationsOrDisplaceScript()
    {
        using var profile = new TransactionProfile();
        var root = Path.Combine(profile.Root, "双篇");
        foreach (var file in new[]
        {
            "Config.exe",
            "东/东.exe",
            "西/settings.exe",
            "西/開始.cmd",
            "Patcher/Patcher.exe",
            "Config/Config.exe"
        })
            Place(root, file);
        var result = await Scanner().ScanAsync(root, []);
        Assert.Equal(ScanStatus.Completed, result.Status);
        Assert.False(result.IsPartial);
        Assert.Equal(2, result.Candidates.Length);
        Assert.Equal("东.exe",
            Path.GetFileName(Assert.Single(result.Candidates.Single(c => c.Name == "东").Executables)));
        Assert.Equal("開始.cmd",
            Path.GetFileName(Assert.Single(result.Candidates.Single(c => c.Name == "西").Executables)));
        foreach (var tool in new[] { "Patcher", "Config" })
        {
            var support = await Picker().ReadAsync(Path.Combine(root, tool));
            Assert.Equal(tool + ".exe", Assert.Single(support.Choices).Label);
            Assert.Null(support.AutomaticChoice);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameStemEngineDataPrioritizesThePlayerInBothPickersWithoutDroppingAlternatives(bool unity)
    {
        using var profile = new TransactionProfile();
        var root = Path.Combine(profile.Root, "Release JP");
        foreach (var file in new[] { "AAlternate.exe", "Player.exe" }) Place(root, file);
        if (unity)
            Directory.CreateDirectory(Path.Combine(root, "player_Data"));
        else Place(root, "PLAYER.pck");
        var result = await Scanner().ScanAsync(root, []);
        string[] expected = ["Player.exe", "AAlternate.exe"];
        Assert.Equal(expected, Assert.Single(result.Candidates).Executables.Select(Path.GetFileName));
        var picker = await Picker().ReadAsync(root);
        Assert.Equal(expected, picker.Choices.Select(c => c.Label));
        Assert.Null(picker.AutomaticChoice);
    }

    [Fact]
    public async Task RoleWordWithIndependentPlayerDataIsStillRecognized()
    {
        using var profile = new TransactionProfile();
        var root = Path.Combine(profile.Root, "海外版");
        Place(root, "Helper.exe");
        Place(root, "Helper.pck");
        Assert.Single((await Scanner().ScanAsync(root, [])).Candidates);
        Assert.Equal("Helper.exe", (await Picker().ReadAsync(root)).AutomaticChoice?.Label);
    }

    [Fact]
    public async Task PreviouslyConfirmedExplicitHelperNamedGameStillUsesItsSavedPosition()
    {
        await using var fixture = new LaunchFixture();
        fixture.Set("game");
        var installation = fixture.Library.Entry.Installations[0] with
        {
            Executable = Path.Combine(fixture.Game, "helper.exe")
        };
        fixture.Library.Entry = fixture.Library.Entry with { Installations = [installation] };
        await fixture.Approve();
        var prepared = await fixture.Service.PrepareAsync(new("g"));
        Assert.Equal(LaunchOutcome.Ready, prepared.Outcome);
        Assert.Equal(installation.Executable, prepared.Snapshot!.Installation.Executable);
    }

    [Fact]
    public async Task BinaryDirectoryUsesObservedOwnerTitleAndKeepsPhysicalFolderForDuplicateChecks()
    {
        using var profile = new TransactionProfile();
        var root = Path.Combine(profile.Root, "潮汐");
        var folder = Path.Combine(root, "Binaries", "Win64");
        Place(folder, "Tide-Win64-Shipping.exe");
        var scanner = Scanner();
        var candidate = Assert.Single((await scanner.ScanAsync(root, [])).Candidates);
        Assert.Equal("潮汐", candidate.Name);
        Assert.Equal(folder, candidate.Folder.StoredPath);
        Assert.Equal("Win64",
            Assert.Single((await scanner.ScanAsync(Path.GetDirectoryName(folder)!, [])).Candidates).Name);
        Assert.Equal("Win64", Assert.Single((await scanner.ScanAsync(folder, [])).Candidates).Name);
    }
}
