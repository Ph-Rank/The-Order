using TheOrder.Platform.Windows;

namespace TheOrder.WinUI.Views;

public sealed partial class PluginsPage : Page
{
    private readonly WindowsIllusoryBody player;
    private static readonly int[] FrameLimits = IllusoryBodyPreference.FrameLimits.ToArray();
    private IllusoryBodyPluginState? current;
    private CancellationTokenSource? download;
    private bool busy, rendering;

    public PluginsPage(WindowsIllusoryBody player)
    {
        this.player = player;
        InitializeComponent();
        PluginMessage.RegisterPropertyChangedCallback(TextBlock.TextProperty,
            (_, _) => PluginMessage.Visibility = VisibilityFor.Text(PluginMessage.Text));
        FrameLimit.ItemsSource = FrameLimits.Select(rate => rate == 0 ? UiText.Get("跟随屏幕") : $"{rate} FPS").ToArray();
        Loaded += async (_, _) => await RunAsync();
    }

    private void OnPluginsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var side = width < 520 ? 16 : 32;
        PluginColumn.Width = OptionsColumn.Width = Math.Min(width, PluginColumn.MaxWidth);
        PluginColumn.Padding = new Thickness(side, 0, side, 32);
        OptionsColumn.Padding = new Thickness(side, 8, side, 32);
        DetailsHeading.Padding = new Thickness(side, 0, side, 16);
        ArrangeCommands(width);
    }

    private void ArrangeCommands(double width)
    {
        bool updating = current?.Availability == IllusoryBodyAvailability.UpgradeAvailable;
        var compact = width < (updating ? 760 : 570);
        Grid.SetRow(PluginCommands, compact ? 1 : 0);
        Grid.SetColumn(PluginCommands, compact ? 0 : 2);
        Grid.SetColumnSpan(PluginCommands, compact ? 3 : 1);
        PluginCommands.Margin = new Thickness(0, compact ? 12 : 0, 0, 0);
        bool wrap = updating && width < 450;
        Grid.SetRow(Actions, wrap ? 1 : 0);
        Grid.SetColumn(Actions, wrap ? 0 : 1);
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        if (!busy && OpenSettings.Visibility == Visibility.Visible) ShowSettings(true);
    }

    private void OnPluginsBack(object sender, RoutedEventArgs e) => TryGoBack();

    internal void TryGoBack()
    {
        if (PluginDetails.Visibility == Visibility.Visible) ShowSettings(false);
    }

    private void ShowSettings(bool show)
    {
        if (!busy && OpenSettings.Visibility == Visibility.Visible) PluginMessage.Text = current?.Settings.Warning ?? "";
        FrameworkElement hide = show ? Overview : PluginDetails;
        hide.Visibility = Visibility.Collapsed;
        InteractionMotion.StopPage(hide);
        InteractionMotion.EnterPage(show ? PluginDetails : Overview, show ? PageMotion.Forward : PageMotion.Back);
        OptionsScroll.ChangeView(null, 0, null, true);
        var target = show ? PluginsBack : OpenSettings;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (target.IsLoaded && target.Visibility == Visibility.Visible) target.Focus(FocusState.Programmatic);
        });
    }

    private async void OnDownload(object sender, RoutedEventArgs args)
    {
        if (busy) return;
        using var cancellation = download = new();
        DownloadProgress.IsIndeterminate = true;
        DownloadProgress.Visibility = Visibility.Visible;
        DownloadButton.Visibility = UninstallButton.Visibility = Visibility.Collapsed;
        CancelDownloadButton.Visibility = Visibility.Visible;
        CancelDownloadButton.IsEnabled = true;
        PluginMessage.Text = UiText.Get("正在检查插件发行包…");
        var progress = new Progress<AppUpdateTransfer>(transfer =>
        {
            if (download != cancellation) return;
            DownloadProgress.IsIndeterminate = transfer.Total <= 0;
            if (transfer.Total > 0) DownloadProgress.Value = 100d * transfer.Received / transfer.Total;
            CancelDownloadButton.IsEnabled = transfer.Total > 0 && !cancellation.IsCancellationRequested;
            PluginMessage.Text = UiText.Get("正在安装超分插件…");
        });
        try
        {
            await RunAsync(async () => await player.InstallAsync(progress, cancellation.Token)
                ? current?.Availability == IllusoryBodyAvailability.UpgradeAvailable
                    ? "插件已更新，原有设置已保留。"
                    : "插件安装完成。可在此处启用。"
                : "插件尚未提供可安装的发行包。");
        }
        finally
        {
            download = null;
            DownloadProgress.Visibility = CancelDownloadButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCancelDownload(object sender, RoutedEventArgs args)
    {
        CancelDownloadButton.IsEnabled = false;
        download?.Cancel();
    }

    private async void OnUninstall(object sender, RoutedEventArgs args)
    {
        if (busy) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = UiText.Get("卸载 Illusory Body 插件？"),
            Content = new TextBlock
            {
                Text = UiText.Get("会移除 The Order 的插件配置。由 The Order 安装的 IB 也会卸载，IB 的用户设置会保留。"),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = UiText.Get("卸载插件"),
            CloseButtonText = UiText.Get("取消"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowInShellAsync() != ContentDialogResult.Primary) return;
        await RunAsync(async () => await player.UninstallAsync() ? "插件已卸载。" : "插件已卸载，部分已占用的运行文件仍保留。");
    }

    private async void OnTogglePlugin(object sender, RoutedEventArgs args)
    {
        if (rendering || busy || current is not { Settings.ReadOnly: false } state) return;
        var enabled = EnablePlugin.IsOn;
        await RunAsync(async () =>
        {
            await player.SaveAsync(state.Settings.Preference with { Enabled = enabled });
            return "";
        });
    }

    private void OnEffectChanged(object sender, SelectionChangedEventArgs args)
    {
        if (SavePowerOnStillImages is not null)
            SavePowerOnStillImages.IsEnabled = Effect.IsEnabled && Effect.SelectedIndex == (int)IllusoryBodyEffect.CuNNy;
    }

    private async void OnSave(object sender, RoutedEventArgs args)
    {
        if (busy || current is not { Settings.ReadOnly: false } state ||
            Effect.SelectedIndex < 0 || DisplayMode.SelectedIndex < 0 || Gpu.SelectedIndex < 0 ||
            FrameLimit.SelectedIndex < 0)
            return;
        var saved = state.Settings.Preference with
        {
            Effect = (IllusoryBodyEffect)Effect.SelectedIndex,
            Display = (IllusoryBodyDisplay)DisplayMode.SelectedIndex,
            Gpu = Gpu.SelectedIndex > 2 ? IllusoryBodyGpu.Automatic : (IllusoryBodyGpu)Gpu.SelectedIndex,
            GpuDevice = Gpu.SelectedIndex > 2 ? state.Settings.Preference.GpuDevice : null,
            FrameLimit = FrameLimits[FrameLimit.SelectedIndex],
            SavePowerOnStillImages = SavePowerOnStillImages.IsOn
        };
        await RunAsync(async () =>
        {
            await player.SaveAsync(saved);
            return "超分设置已保存。";
        });
    }

    private async Task RunAsync(Func<Task<string>>? action = null)
    {
        if (busy) return;
        busy = true;
        SetEnabled();
        try
        {
            if (action is not null) PluginMessage.Text = UiText.Get(await action());
        }
        catch (OperationCanceledException)
        {
            PluginMessage.Text = UiText.Get("已取消插件下载。");
        }
        catch (AppUpdateException error)
        {
            PluginMessage.Text = UiText.Get(error.Message);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            PluginMessage.Text = UiText.Get("插件操作未完成，请稍后重试。");
        }
        finally
        {
            try
            {
                current = await player.ReadAsync();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                current = null;
                PluginMessage.Text = UiText.Get("无法检查超分插件。");
            }
            busy = false;
            Render();
        }
    }

    private void Render()
    {
        rendering = true;
        try
        {
            var state = current;
            var availability = state?.Availability ?? IllusoryBodyAvailability.Missing;
            AvailabilityText.Text = availability switch
            {
                IllusoryBodyAvailability.Ready => string.Format(UiText.Get("已安装 {0}"), state!.Version),
                IllusoryBodyAvailability.UpgradeAvailable => string.Format(UiText.Get("已安装 {0}，可更新至 {1}。"),
                    state!.Version, IllusoryBodyRelease.Pinned.Current.PackageVersion),
                IllusoryBodyAvailability.UpdateRequired => UiText.Get("插件安装需要修复，请重新下载。"),
                IllusoryBodyAvailability.Unsupported => UiText.Get("需要 Windows 11 24H2 或更新版本。"),
                _ => UiText.Get("尚未安装 Illusory Body。")
            };
            DownloadLabel.Text = UiText.Get(availability == IllusoryBodyAvailability.UpgradeAvailable
                ? "下载并更新"
                : "下载并安装");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(DownloadButton, DownloadLabel.Text);
            DownloadButton.Visibility = availability is IllusoryBodyAvailability.Missing or
                IllusoryBodyAvailability.UpdateRequired or IllusoryBodyAvailability.UpgradeAvailable
                ? Visibility.Visible : Visibility.Collapsed;
            var installed = availability is IllusoryBodyAvailability.Ready or IllusoryBodyAvailability.UpgradeAvailable;
            EnablePlugin.Visibility = OpenSettings.Visibility = UninstallButton.Visibility = VisibilityFor.When(installed);
            InstallSurface.Visibility = Description.Visibility = VisibilityFor.When(!installed);
            PluginCommands.Padding = new Thickness(0, 0, installed ? 30 : 0, 0);
            ArrangeCommands(ActualWidth);
            if (!installed) TryGoBack();
            var options = state?.Settings.Preference ?? new IllusoryBodyPreference();
            EnablePlugin.IsOn = options.Enabled;
            Effect.SelectedIndex = (int)options.Effect;
            DisplayMode.SelectedIndex = (int)options.Display;
            var gpus = new List<string> { UiText.Get("自动"), UiText.Get("低功耗"), UiText.Get("高性能") };
            if (options.GpuDevice is not null) gpus.Add(UiText.Get("沿用已保存的显卡"));
            Gpu.ItemsSource = gpus;
            Gpu.SelectedIndex = options.GpuDevice is null ? (int)options.Gpu : 3;
            FrameLimit.SelectedIndex = Array.IndexOf(FrameLimits, options.FrameLimit);
            SavePowerOnStillImages.IsOn = options.SavePowerOnStillImages;
            if (state?.Settings.Warning is { } warning) PluginMessage.Text = warning;
            SetEnabled();
        }
        finally
        {
            rendering = false;
        }
    }

    private void SetEnabled()
    {
        DownloadButton.IsEnabled = UninstallButton.IsEnabled = OpenSettings.IsEnabled = !busy;
        EnablePlugin.IsEnabled = Effect.IsEnabled = DisplayMode.IsEnabled = Gpu.IsEnabled =
            FrameLimit.IsEnabled = SaveSettings.IsEnabled = !busy && current is { Settings.ReadOnly: false };
        SavePowerOnStillImages.IsEnabled = Effect.IsEnabled && Effect.SelectedIndex == (int)IllusoryBodyEffect.CuNNy;
    }
}
