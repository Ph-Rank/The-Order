using System.Text.Json;
using TheOrder.Application;

namespace TheOrder.Platform.Windows;

// Optional profile-bound companion. Required profile components and old UI
// settings are unchanged; the existing exclusive profile lease owns writes.
public sealed class WatchLinkPreferencesStore(NativeConfiguration configuration) : IAsyncDisposable
{
    public const string FileName = "native-watch-links-v1.json";

    private sealed record Envelope(int Version, Guid ProfileId, Guid StoreId, WatchLinkSort Sort);

    private readonly ProfilePreferencesFile file = new(configuration, FileName, typeof(WatchLinkPreferencesStore),
        "需要独立的 Native 资料身份。", null);

    private static PreferenceRead<WatchLinkSort> Decode(byte[] bytes, NativeProfileStore profile)
    {
        try
        {
            if (bytes.Length > 4096) throw new JsonException();
            using var doc = JsonDocument.Parse(bytes);
            var names = new HashSet<string>();
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                doc.RootElement.EnumerateObject().Any(x => !names.Add(x.Name)))
                throw new JsonException();
            var item = JsonSerializer.Deserialize<Envelope>(bytes, ProfileJson.Strict) ?? throw new JsonException();
            if (item.Version != 1 || item.ProfileId != profile.Manifest.ProfileId ||
                item.StoreId != profile.Manifest.StoreId || !Enum.IsDefined(item.Sort))
                throw new JsonException();
            return new(item.Sort);
        }
        catch (JsonException)
        {
            return new(WatchLinkSort.BilibiliFirst, Warning: "观看排序设置暂不可读取，原文件保留。", ReadOnly: true);
        }
    }

    public Task<PreferenceRead<WatchLinkSort>> LoadAsync(CancellationToken cancellation = default) =>
        file.LoadAsync(new PreferenceRead<WatchLinkSort>(WatchLinkSort.BilibiliFirst), Decode, cancellation);

    public Task SaveAsync(WatchLinkSort sort, CancellationToken cancellation = default)
    {
        if (!Enum.IsDefined(sort)) throw new InvalidDataException("观看排序无效。");
        return file.SaveAsync(profile => new Envelope(1, profile.Manifest.ProfileId, profile.Manifest.StoreId, sort),
            Decode, cancellation);
    }

    public ValueTask DisposeAsync() => file.DisposeAsync();
}
