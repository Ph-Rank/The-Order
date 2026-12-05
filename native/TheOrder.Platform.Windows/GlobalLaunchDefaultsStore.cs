using System.Text.Json;
using TheOrder.Application;

namespace TheOrder.Platform.Windows;

// Optional native component. Same profile lease, directory pins and atomic writer;
// no new manifest requirement, profile migration, or remote cache dependency.
public sealed class GlobalLaunchDefaultsStore(NativeConfiguration configuration, Func<PersistenceStage, Task>? probe = null)
    : IGlobalLaunchDefaultsStore, IAsyncDisposable
{
    public const string FileName = "native-global-launch-v1.json";
    private sealed record Envelope(int Version, Guid ProfileId, Guid StoreId, GlobalLaunchDefaults Defaults);
    private const int MaximumBytes = 131072;
    private readonly ProfilePreferencesFile file = new(configuration, FileName, typeof(GlobalLaunchDefaultsStore),
        "Native profile required", probe, MaximumBytes);

    private static GlobalLaunchDefaultsRead Decode(byte[] bytes, NativeProfileStore profile)
    {
        try
        {
            if (bytes.Length > MaximumBytes) throw new InvalidDataException();
            using var doc = JsonDocument.Parse(bytes);
            CheckDuplicates(doc.RootElement);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("Version", out var v)
                || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version != 1)
                return new(new(), "全局启动设置版本不受支持，原文件保留；继承设置的启动已暂停。", true);
            var e = JsonSerializer.Deserialize<Envelope>(bytes, ProfilePreferencesFile.JsonOptions) ?? throw new JsonException();
            if (e.ProfileId != profile.Manifest.ProfileId || e.StoreId != profile.Manifest.StoreId)
                return new(new(), "全局启动设置不属于当前资料，原文件保留；继承设置的启动已暂停。", true);
            LaunchPolicy.Validate(e.Defaults);
            return new(e.Defaults);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
        { return new(new(), "全局启动设置无法安全读取，原文件保留；继承设置的启动已暂停。", true); }
    }
    private static void CheckDuplicates(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in value.EnumerateObject()) { if (!names.Add(p.Name)) throw new JsonException(); CheckDuplicates(p.Value); }
    }
    public Task<GlobalLaunchDefaultsRead> LoadAsync(CancellationToken cancellation = default) =>
        file.LoadAsync(new GlobalLaunchDefaultsRead(new()), Decode, cancellation);

    public Task SaveAsync(GlobalLaunchDefaults value, CancellationToken cancellation = default)
    {
        LaunchPolicy.Validate(value);
        return file.SaveAsync(profile => new Envelope(1, profile.Manifest.ProfileId, profile.Manifest.StoreId, value),
            Decode, read => (read.Warning, read.ReadOnly), cancellation);
    }

    public ValueTask DisposeAsync() => file.DisposeAsync();
}
