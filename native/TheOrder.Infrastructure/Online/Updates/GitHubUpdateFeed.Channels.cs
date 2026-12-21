namespace TheOrder.Infrastructure.Online;

public sealed partial class GitHubUpdateFeed
{
    public static readonly Uri ChannelsUri =
        new($"https://api.github.com/repos/{AppUpdateIdentity.Repository}/releases?per_page=30");

    public async Task<AppUpdateRelease?> LatestAsync(AppUpdateChannel channel, CancellationToken cancellation)
    {
        if (!Enum.IsDefined(channel)) throw new ArgumentOutOfRangeException(nameof(channel));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            using var json = await ReleaseJsonAsync(channel == AppUpdateChannel.Stable ? LatestUri : ChannelsUri,
                2 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            if (json is null) return null;
            var roots = channel == AppUpdateChannel.Stable
                ? new[] { json.RootElement }
                : json.RootElement.EnumerateArray().Take(30).ToArray();
            var candidates = new List<(AppUpdateVersion Version, JsonElement Root)>();
            foreach (var entry in roots)
            {
                if (entry.GetProperty("draft").GetBoolean() ||
                    !AppUpdateVersion.TryParse(entry.GetProperty("tag_name").GetString(), out var version) ||
                    entry.GetProperty("prerelease").GetBoolean() != (version.Beta is not null) ||
                    channel == AppUpdateChannel.Stable && version.Beta is not null)
                    continue;
                if (entry.GetProperty("assets").EnumerateArray()
                    .Any(a => a.GetProperty("name").GetString() == "update-channel.json"))
                    candidates.Add((version, entry));
            }
            if (candidates.Count == 0) return null; // Legacy beta.1 is intentionally ineligible.
            var (selected, root) = candidates.MaxBy(candidate => candidate.Version);
            if (candidates.Count(c => c.Version == selected) > 1)
                throw new AppUpdateException("更新版本存在冲突，未选择安装包。");
            var assets = root.GetProperty("assets").EnumerateArray().ToArray();
            var versionText = selected.Text;
            ReleaseAsset Asset(string name) =>
                PublishedAsset(assets, name) is { } asset &&
                    AppUpdateIdentity.ValidAsset(asset.DownloadUri, versionText, name)
                    ? asset : throw new AppUpdateException("更新附件不完整或校验信息无效。");
            var contract = Asset("update-channel.json");
            if (contract.Bytes is < 2 or > 16384) throw new AppUpdateException("通道兼容信息无效。");
            var bytes = await ReadVerifiedAsync(contract, "application/octet-stream", 16384,
                "通道兼容信息校验失败。", timeout.Token).ConfigureAwait(false);
            using var manifest = JsonDocument.Parse(bytes);
            var m = manifest.RootElement;
            if (m.GetProperty("schema").GetInt32() != 1 || m.GetProperty("profileContract").GetInt32() != 1
                || m.GetProperty("version").GetString() != versionText
                || m.GetProperty("installationIdentity")
                    .GetString() != "TheOrder.Setup.F7940B13-6814-42F7-AB71-69A9901D7DB3")
                throw new AppUpdateException("该版本不支持安全切换通道，未启用安装。");
            var setup = Asset(AppUpdateIdentity.InstallerName(versionText));
            var notes = Notes(root.TryGetProperty("body", out var body) ? body.GetString() : null);
            var release = new AppUpdateRelease(versionText, notes, setup.DownloadUri, setup.Bytes,
                setup.Sha256)
            { ChannelProtocol = 1 };
            AppUpdateIdentity.Validate(release);
            return release;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new AppUpdateException("检查更新超时，请稍后重试。");
        }
        catch (HttpRequestException)
        {
            throw new AppUpdateException("暂时无法连接更新服务，请稍后重试。");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or
            UriFormatException or FormatException or OverflowException)
        {
            throw new AppUpdateException("更新服务信息不完整，未开始安装。");
        }
    }
}
