using System.Text.Json;

namespace TheOrder.Platform.Windows;

public sealed class UpdateChannelPreferencesStore(NativeConfiguration configuration) : IAppUpdateChannelStore
{
    public const string FileName = "native-update-channel-v1.json";

    private sealed record Envelope(int Version, Guid ProfileId, Guid StoreId, AppUpdateChannel Channel);

    private readonly SemaphoreSlim queue = new(1, 1);

    private Envelope? Read(NativeProfileStore profile)
    {
        var path = Path.Combine(profile.Root, FileName);
        try
        {
            using var file = WindowsFilesystemIdentity.OpenChecked(path);
            if (file.Length > 4096) throw new InvalidDataException("更新通道偏好无效，未更改原文件。");
            var value = JsonSerializer.Deserialize<Envelope>(file, ProfileJson.Strict);
            if (value is null || value.Version != 1 || value.ProfileId != profile.Manifest.ProfileId ||
                value.StoreId != profile.Manifest.StoreId || !Enum.IsDefined(value.Channel))
                throw new InvalidDataException("更新通道偏好不属于当前资料或版本不受支持。");
            return value;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public Task<AppUpdateChannel?> LoadAsync(CancellationToken cancellation) =>
        NativeProfileAccess.WithPinnedProfileAsync(configuration, queue, _ => Read(Required())?.Channel, cancellation);

    public Task SaveAsync(AppUpdateChannel channel, CancellationToken cancellation)
    {
        if (!Enum.IsDefined(channel)) throw new ArgumentOutOfRangeException(nameof(channel));
        return NativeProfileAccess.RunFileAsync(configuration, queue, async root =>
        {
            var profile = Required();
            _ = Read(profile);
            cancellation.ThrowIfCancellationRequested();
            var value = new Envelope(1, profile.Manifest.ProfileId, profile.Manifest.StoreId, channel);
            return await WindowsAtomicFile.WriteAsync(Path.Combine(root, FileName),
                JsonSerializer.SerializeToUtf8Bytes(value)).ConfigureAwait(false);
        }, cancellation);
    }

    private NativeProfileStore Required() =>
        configuration.Profile ?? throw new AppUpdateException("当前资料无法保存更新通道。");
}
