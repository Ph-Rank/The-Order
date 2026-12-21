using System.Text.Json;
using TheOrder.Application.Playground;

namespace TheOrder.Platform.Windows;

// A tiny optional-entry preference can be read without opening chat, credentials or providers.
public sealed class WindowsPlaygroundNavigation(NativeConfiguration configuration)
{
    private readonly PlaygroundDisk disk = new(configuration);

    private sealed record Preference(int Version, PlaygroundIdentity Identity, bool Visible);

    public Task<bool> ReadVisibleAsync(CancellationToken cancellation = default) =>
        disk.WithDirectory(false, folder => Task.FromResult(ReadVisible(folder)), cancellation);

    private bool ReadVisible(string? folder)
    {
        var data = folder is null ? null : PlaygroundDisk.ReadBytes(Path.Combine(folder, "navigation-v1.json"));
        if (data is null) return true;
        if (data.Length > 4096) throw new InvalidDataException("Playground 入口设置过大，原文件已保留。");
        var value = JsonSerializer.Deserialize<Preference>(data, PlaygroundDisk.Json);
        if (value is null || value.Version != 1 || value.Identity != disk.Identity)
            throw new InvalidDataException("Playground 入口设置不属于当前资料环境或版本不受支持。");
        return value.Visible;
    }

    public async Task SetVisibleAsync(bool visible, CancellationToken cancellation = default)
    {
        await disk.WithDirectory(true, async folder =>
        {
            // Check ownership under the same lease as the replacement.
            _ = ReadVisible(folder);
            var data = JsonSerializer.SerializeToUtf8Bytes(new Preference(1, disk.Identity, visible));
            cancellation.ThrowIfCancellationRequested();
            await WindowsAtomicFile.WriteAsync(Path.Combine(folder!, "navigation-v1.json"), data).ConfigureAwait(false);
            return true;
        }, cancellation).ConfigureAwait(false);
    }
}
