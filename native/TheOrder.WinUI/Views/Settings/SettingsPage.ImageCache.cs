using TheOrder.Presentation;
using TheOrder.Platform.Windows;

namespace TheOrder.WinUI.Views;

public sealed class ImageCacheRow(ImageCacheKind kind, string title, string id) : ObservableState
{
    public ImageCacheKind Kind => kind;
    public string Title => title;
    public string SizeId => id + "Size";
    public string ClearId => "Clear" + id;
    public string ClearName => "清理" + title;
    public string Size { get; internal set => Set(ref field, value); } = "—";
    public bool CanClear { get; internal set => Set(ref field, value); }
    internal bool HasData { get; set; }
}

public sealed partial class SettingsPage
{
    private readonly ImageCacheStorage imageCacheStorage;
    private bool cacheBusy;

    private ImageCacheRow[] CacheRows { get; } =
    [
        new(ImageCacheKind.OnlineArtwork, "在线图片", "OnlineArtworkCache"),
        new(ImageCacheKind.Thumbnails, "缩略图", "ThumbnailCache"),
        new(ImageCacheKind.HeroFrames, "横幅与玻璃成品", "HeroFrameCache")
    ];

    private async void OnRefreshImageCache(object sender, RoutedEventArgs e) => await RefreshImageCacheAsync();

    private async Task RefreshImageCacheAsync()
    {
        if (cacheBusy) return;
        SetCacheBusy(true);
        ShowCacheStatus("正在统计…");
        var incomplete = false;
        try
        {
            foreach (var row in CacheRows)
            {
                try
                {
                    var usage = await imageCacheStorage.InspectAsync(row.Kind);
                    ShowCacheUsage(row, usage);
                    incomplete |= usage.SkippedFiles > 0;
                }
                catch
                {
                    ShowCacheUsage(row, null);
                    incomplete = true;
                }
            }
            ShowCacheStatus(incomplete ? "部分缓存暂时无法统计。" : "");
        }
        finally
        {
            SetCacheBusy(false);
        }
    }

    private async void OnClearImageCache(object sender, RoutedEventArgs e)
    {
        if (cacheBusy || sender is not Button { Tag: ImageCacheRow { CanClear: true } row }) return;
        SetCacheBusy(true);
        try
        {
            var dialog = this.Confirmation("清理" + row.Title, row.Kind == ImageCacheKind.OnlineArtwork
                ? "已下载的在线图片将按需重新下载。" : "这些图片会在下次需要时重新生成。", "清理");
            if (await dialog.ShowInShellAsync() != ContentDialogResult.Primary) return;
            ShowCacheStatus("正在清理…");
            var usage = await imageCacheStorage.ClearAsync(row.Kind);
            ShowCacheUsage(row, usage);
            ShowCacheStatus(usage.SkippedFiles == 0
                ? $"已清理 {CacheSize(usage.RemovedBytes)}。"
                : $"已清理 {CacheSize(usage.RemovedBytes)}，部分文件暂时无法清理。");
        }
        catch
        {
            ShowCacheStatus("缓存清理未完成，请重新统计后重试。");
        }
        finally
        {
            SetCacheBusy(false);
        }
    }

    private void SetCacheBusy(bool busy)
    {
        cacheBusy = busy;
        RefreshImageCache.IsEnabled = !busy;
        foreach (var row in CacheRows) row.CanClear = !busy && row.HasData;
    }

    private static void ShowCacheUsage(ImageCacheRow row, ImageCacheUsage? usage)
    {
        row.HasData = usage is { Bytes: > 0 };
        row.Size = usage is { } value
            ? (value.SkippedFiles > 0 ? "已知 " : "") + CacheSize(value.Bytes)
            : "无法统计";
    }

    private void ShowCacheStatus(string message)
    {
        ImageCacheStatus.Text = message;
        ImageCacheStatus.Visibility = VisibilityFor.Text(message);
    }

    private static string CacheSize(long bytes)
    {
        const long KiB = 1024, MiB = 1024 * KiB, GiB = 1024 * MiB;
        if (bytes >= GiB) return $"{bytes / (double)GiB:0.##} GiB";
        if (bytes >= MiB) return $"{bytes / (double)MiB:0.##} MiB";
        if (bytes >= KiB) return $"{bytes / (double)KiB:0.##} KiB";
        return $"{bytes:N0} B";
    }
}
