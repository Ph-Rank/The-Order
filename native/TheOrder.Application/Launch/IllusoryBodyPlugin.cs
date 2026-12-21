using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheOrder.Application;

public enum IllusoryBodyEffect { Anime4K, CuNNy, RavuLite, PixelArt }

public enum IllusoryBodyDisplay { Window, Fullscreen }

public enum IllusoryBodyGpu { Automatic, MinimumPower, HighPerformance }

public sealed record IllusoryBodyGpuDevice(uint Index, uint Vendor, uint Device)
{
    public bool IsValid() => Index <= int.MaxValue && Vendor is > 0 and <= ushort.MaxValue
        && Device is > 0 and <= ushort.MaxValue;
}

public sealed record IllusoryBodyPreference(bool Enabled = false,
    IllusoryBodyEffect Effect = IllusoryBodyEffect.Anime4K,
    IllusoryBodyDisplay Display = IllusoryBodyDisplay.Window, IllusoryBodyGpu Gpu = IllusoryBodyGpu.Automatic,
    int FrameLimit = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IllusoryBodyGpuDevice? GpuDevice = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SavePowerOnStillImages = false)
{
    public static ReadOnlySpan<int> FrameLimits => [0, 24, 30, 60, 120];

    public bool IsValid() => Enum.IsDefined(Effect) && Enum.IsDefined(Display) && Enum.IsDefined(Gpu)
        && FrameLimits.Contains(FrameLimit)
        && (GpuDevice is null || (Gpu == IllusoryBodyGpu.Automatic && GpuDevice.IsValid()));
}

// The build tools consume the same pins. Runtime never trusts a loose file next to the executable.
public sealed record IllusoryBodyRelease(long ArchiveBytes, string SourceRevision, string ManifestSha256,
    IllusoryBodyRelease.Player Current, IllusoryBodyRelease.Player Previous)
{
    public const string Repository = "Ph-Rank/Illusory-Body";
    public const string PackageFamily = "VNUpscaler.Player.TheOrder_mr0h90p6xb9sy";
    public const string Manifest = "BUILD-MANIFEST.json";
    public const string IdentityArchive = "Illusory-Body-The-Order-Identity-x64.zip";

    public sealed record Player(string Version, string ArchiveSha256, string IdentityRevision,
        string IdentityArchiveSha256, string IdentityManifestSha256)
    {
        public string PackageVersion => Version + ".0";
        public string PackageFullName => $"VNUpscaler.Player.TheOrder_{PackageVersion}_x64__mr0h90p6xb9sy";
    }

    public string Tag => "v" + Current.Version;
    public string Archive => $"Illusory-Body-{Current.Version}-test-win-x64.zip";

    public static IllusoryBodyRelease Pinned { get; } = Load();

    private static IllusoryBodyRelease Load()
    {
        using var stream = typeof(IllusoryBodyRelease).Assembly
            .GetManifestResourceStream("TheOrder.Application.IllusoryBodyRelease.json");
        return JsonSerializer.Deserialize<IllusoryBodyRelease>(stream!, JsonSerializerOptions.Strict)
            ?? throw new InvalidDataException("Missing packaged IB release.");
    }
}

public interface IIllusoryBodyFeed
{
    Task<ReleaseAsset?> FindAsync(CancellationToken cancellation);

    Task CopyAsync(ReleaseAsset asset, Stream target, IProgress<AppUpdateTransfer> progress,
        CancellationToken cancellation);
}
