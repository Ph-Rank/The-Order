using System.Collections.Immutable;

namespace TheOrder.Domain;

public sealed record Installation(string Id, string Folder, string? Executable, ImmutableArray<string> Arguments,
    string? WorkingDirectory = null)
{
    public string? SaveFolder { get; init; }
    public string? SteamAppId { get; init; }
    public LaunchCompatibility? Compatibility { get; init; }

    // ImmutableArray record equality alone would reject unchanged arguments after a round trip.
    public bool SameFacts(Installation other) => this == other
        || Arguments.SequenceEqual(other.Arguments) && (this with { Arguments = other.Arguments }) == other;

    internal void ValidateLaunchSettings()
    {
        LibraryEntry.ValidateLocalPath(SaveFolder);
        if (SteamAppId != null && !CatalogIds.IsStoredNumber(SteamAppId))
            throw new InvalidDataException("Steam 编号无效。");
        Compatibility?.Validate(SteamAppId);
    }
}

public enum LaunchOverride { Inherit, Enabled, Disabled }

public sealed record LaunchAuxiliaries(LaunchOverride LocaleEmulator = LaunchOverride.Inherit,
    LaunchOverride Magpie = LaunchOverride.Inherit, LaunchOverride BackgroundMute = LaunchOverride.Inherit);

public sealed record LaunchCompatibility(bool Administrator = false, bool HighDpi = false,
    string? LocaleEmulator = null, string? ScalingTool = null, bool UseSteam = false, bool MuteInBackground = false)
{
    // Null is a legacy configuration, whose exact behavior is preserved. Only new
    // installations and an explicit reset adopt the current global defaults.
    public LaunchAuxiliaries? Auxiliaries { get; init; }

    public const string EmulatorExecutable = "LEProc.exe";
    public const string ScalerExecutable = "Magpie.exe";

    // Check both the stored override and the effective options after inheritance.
    public bool ConflictsWithSteam(string? steamId) =>
        UseSteam && (steamId is null || Administrator || HighDpi || LocaleEmulator is not null);

    public bool ConflictsWithDpi() => Administrator && HighDpi;

    internal void Validate(string? steamId)
    {
        if (Auxiliaries is { } tools && (!Enum.IsDefined(tools.LocaleEmulator) ||
            !Enum.IsDefined(tools.Magpie) || !Enum.IsDefined(tools.BackgroundMute)))
            throw new InvalidDataException("游戏启动覆盖选项无效。");

        LibraryEntry.ValidateLocalPath(LocaleEmulator);
        LibraryEntry.ValidateLocalPath(ScalingTool);

        bool wrongEmulator = LocaleEmulator != null && !Path.GetFileName(LocaleEmulator)
            .Equals(EmulatorExecutable, StringComparison.OrdinalIgnoreCase);
        bool wrongScaler = ScalingTool != null && !Path.GetFileName(ScalingTool)
            .Equals(ScalerExecutable, StringComparison.OrdinalIgnoreCase);
        if (wrongEmulator || wrongScaler || ConflictsWithSteam(steamId) || ConflictsWithDpi())
            throw new InvalidDataException("启动辅助设置不兼容，或外部工具名称无效。");
    }
}
