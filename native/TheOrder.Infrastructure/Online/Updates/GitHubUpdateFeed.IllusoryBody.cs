namespace TheOrder.Infrastructure.Online;

public sealed partial class GitHubUpdateFeed
{
    private static readonly IllusoryBodyRelease Plugin = IllusoryBodyRelease.Pinned;
    private static readonly Uri PluginRelease =
        new($"https://api.github.com/repos/{IllusoryBodyRelease.Repository}/releases/tags/{Plugin.Tag}");

    async Task<ReleaseAsset?> IIllusoryBodyFeed.FindAsync(CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var json = await ReleaseJsonAsync(PluginRelease, 1024 * 1024, timeout.Token).ConfigureAwait(false);
            if (json is null) return null;
            var root = json.RootElement;
            if (root.GetProperty("tag_name").GetString() != Plugin.Tag ||
                root.GetProperty("draft").GetBoolean())
                return null;
            var assets = root.GetProperty("assets").EnumerateArray().ToArray();
            if (PublishedAsset(assets, Plugin.Archive) is not { } item) return null;
            return IsPluginAsset(item) ? item : null;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new AppUpdateException("检查插件下载超时，请稍后重试。");
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new AppUpdateException("暂时无法读取插件发行信息，请稍后重试。");
        }
    }

    private static bool IsPluginAsset(ReleaseAsset asset) =>
        AppUpdateIdentity.SafeHttps(asset.DownloadUri) && asset.DownloadUri.Host == "github.com" &&
            asset.DownloadUri.Query.Length == 0
        && asset.DownloadUri.AbsolutePath == $"/{IllusoryBodyRelease.Repository}/releases/download/{Plugin.Tag}/{Plugin.Archive}"
        && asset.Bytes == Plugin.ArchiveBytes
        && Sha256Hex.IsValid(asset.Sha256)
        && StringComparer.OrdinalIgnoreCase.Equals(asset.Sha256, Plugin.Current.ArchiveSha256);

    Task IIllusoryBodyFeed.CopyAsync(ReleaseAsset asset, Stream target,
        IProgress<AppUpdateTransfer> progress, CancellationToken cancellation)
    {
        if (!IsPluginAsset(asset)) throw new AppUpdateException("插件下载地址或校验信息无效。");
        return CopyVerifiedAssetAsync(asset.DownloadUri, asset.Bytes, asset.Sha256, target, progress, cancellation);
    }
}
