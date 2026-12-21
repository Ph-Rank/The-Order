using System.Security.Cryptography;

namespace TheOrder.Infrastructure.Online;

public sealed class LocalIllusoryBodyFeed(string archivePath, string? expectedSha256 = null) : IIllusoryBodyFeed
{
    private readonly Uri archive = new(Path.GetFullPath(archivePath));

    public async Task<ReleaseAsset?> FindAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        await using var source = File.OpenRead(archive.LocalPath);
        if (source.Length is <= 0 or > AppUpdateIdentity.MaximumInstallerBytes)
            throw new AppUpdateException("插件下载地址或校验信息无效。");
        var hash = expectedSha256 ??
            Convert.ToHexString(await SHA256.HashDataAsync(source, cancellation).ConfigureAwait(false));
        return new(archive, source.Length, hash);
    }

    public async Task CopyAsync(ReleaseAsset asset, Stream target, IProgress<AppUpdateTransfer> progress,
        CancellationToken cancellation)
    {
        if (asset.DownloadUri != archive || !Sha256Hex.IsValid(asset.Sha256)
            || expectedSha256 is not null && !StringComparer.OrdinalIgnoreCase.Equals(asset.Sha256, expectedSha256))
            throw new AppUpdateException("插件下载地址或校验信息无效。");
        await using var source = File.OpenRead(archive.LocalPath);
        if (source.Length != asset.Bytes) throw new AppUpdateException("插件下载地址或校验信息无效。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long transferred = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
        {
            transferred += count;
            if (transferred > asset.Bytes) throw new AppUpdateException("插件下载地址或校验信息无效。");
            hash.AppendData(buffer, 0, count);
            await target.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
        }
        if (transferred != asset.Bytes || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
            Convert.FromHexString(asset.Sha256)))
            throw new AppUpdateException("插件下载地址或校验信息无效。");
        progress.Report(new(transferred, asset.Bytes));
    }
}
