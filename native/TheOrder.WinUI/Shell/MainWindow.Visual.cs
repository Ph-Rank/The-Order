using TheOrder.Presentation;
using TheOrder.WinUI.Views;
using TheOrder.WinUI.Materials;

namespace TheOrder.WinUI;

public sealed partial class MainWindow
{
    private MaterialPolicy? materialPolicy;
    private PreferenceRead<MaterialPreference> material = new(new(), ReadOnly: true);
    private MaterialMode EffectiveMaterialMode => material.Preference.Selection() ?? MaterialMode.Standard;
    private Task materialWrite = Task.CompletedTask;
    internal long PageSwapCount { get; private set; }
    private bool visualWindowVisible = true;
    private bool visualStopped;

    private bool pageMotionFailed, failPageMotionForTest;
    private string? pageMotionFailure;
    private long pageAnimationCount;

    private void InitializeVisualSystem()
    {
        materialPolicy = new(DispatcherQueue, ApplyMaterialPolicy);
        if (Program.TestFlag("VISUAL_TEST")) testPanel!.Probe.ConfigureVisualFixture(materialPolicy);
        UpdateNavigationChrome();
        ApplyMaterialPolicy();
    }

    // One compact labeled rail at every window width.
    private void OnNavigationDisplayModeChanged(NavigationView sender,
        NavigationViewDisplayModeChangedEventArgs args) => UpdateNavigationChrome();

    private void UpdateNavigationChrome()
    {
        if (ContentLayer is null) return;
        ContentLayer.CornerRadius = new CornerRadius(0);
        ContentLayer.BorderThickness = new Thickness(0);
        rail.QueuePosition();
    }

    private void OnPaneToggle(TitleBar sender, object args) => Navigation.IsPaneOpen = !Navigation.IsPaneOpen;

    private void OnShellSizeChanged(object sender, SizeChangedEventArgs args) => rail?.QueuePosition();

    // Separate optional companion leaves the strict native-ui v1 schema unchanged.
    private async Task LoadMaterialPreferencesAsync()
    {
        try
        {
            var read = await Settings.Material.LoadAsync();
            // Legacy Opaque opens as Standard. Do not rewrite the original file on load.
            var mode = read.Preference.Selection() ?? MaterialMode.Standard;
            material = read with { Preference = new(mode.ToString()) };
        }
        catch (Exception)
        {
            material = new(new(), UiText.Get("材质设置未能读取，已使用标准材质；原文件保留。"), ReadOnly: true);
        }
        ApplyMaterialPolicy();
    }

    internal Task SetMaterialModeAsync(MaterialMode mode)
    {
        if (CommandsBlocked || material.ReadOnly || !materialWrite.IsCompleted)
            return materialWrite;
        return ViewCommand.Track(ref materialWrite, () => SaveMaterialModeAsync(mode));
    }

    private async Task SaveMaterialModeAsync(MaterialMode mode)
    {
        SettingsView.SetMaterialSaving(true);
        try
        {
            var choice = new MaterialPreference(mode.ToString());
            await Settings.Material.SaveAsync(choice);
            if (!visualStopped) material = new(choice);
        }
        catch (Exception)
        {
            material = material with { Warning = UiText.Get("材质设置未保存，已保留上次选项；请重试。") };
        }
        finally
        {
            SettingsView.SetMaterialSaving(false);
            if (!visualStopped) ApplyMaterialPolicy();
        }
    }

    // Session polling still samples the platform policy, but only applies changes to the visual tree.
    private (bool Effects, bool Motion, bool HighContrast, MaterialMode Mode,
        ElementTheme Theme, bool Visible, bool Blocked, bool Closing)? appliedMaterialState;

    private void ApplyMaterialPolicy() => ApplyMaterialPolicy(force: true);

    private void ApplyMaterialPolicy(bool force)
    {
        if (visualStopped || materialPolicy is null) return;
        var effectiveMode = EffectiveMaterialMode;
        materialPolicy.AppOpaque = effectiveMode == MaterialMode.Opaque;
        var state = materialPolicy.Apply(Microsoft.UI.Xaml.Application.Current.Resources);
        var visible = visualWindowVisible && AppWindow.IsVisible && App.Instance?.WindowHidden != true;
        var current = (state.EffectsAllowed, state.MotionAllowed, state.HighContrast, effectiveMode,
            Root.ActualTheme, visible, CommandsBlocked, Sessions.Closing);
        if (!force && appliedMaterialState == current) return;
        Views.InteractionMotion.ApplyPolicy(state.MotionAllowed, state.HighContrast);
        Playground.FollowTheme(state.HighContrast);
        RefreshCaptionTheme(state.HighContrast);
        if (startupHomeFade is not null && !CanAnimateStartupHome) HideStartupSurface();
        UpdateStartupTheme(state.HighContrast);
        RefreshStartupLogoLighting();
        // Win10 uses a solid window canvas. That does not disable supported in-app
        // Acrylic or the artwork-owned banner glass; their existing policy is independent.
        ApplyBackdrop(state.EffectsAllowed);
        // Hidden windows hold no glass renderer: stages drop to their XAML layers and release swapchains.
        var stageAllowed = state.EffectsAllowed && visible;
        var highContrast = state.HighContrast;
        DetailsPage.SetStagePolicy(stageAllowed, highContrast, effectiveMode);
        OnlineView.SetStagePolicy(stageAllowed, highContrast, effectiveMode);
        statisticsPage.SetHighContrast(highContrast);
        SettingsView.ShowMaterialState(effectiveMode, material.ReadOnly, material.Warning);
        testPanel?.Probe.ApplyGalleryPolicy(visible);
        if (!state.MotionAllowed && Root.XamlRoot is not null)
        {
            ResetPageMotion();
            rail.QueuePosition();
        }
        appliedMaterialState = current;
    }

    internal void RefreshSystemMaterialPolicy() => materialPolicy?.NotifyNativeSettingsChanged();

    internal void SetVisualWindowVisible(bool visible)
    {
        visualWindowVisible = visible;
        if (!visible)
        {
            DetailsPage.SuspendGameVideos();
            OnlineView.SuspendGameVideos();
        }
        ApplyMaterialPolicy();
    }

    private void AnimatePage(PageMotion motion)
    {
        if (pageMotionFailed || materialPolicy?.MotionAllowed != true || Root.XamlRoot is null || !startupReady)
            return;
        InteractionMotion.EnterPage(PageContent, motion, () =>
        {
            if (failPageMotionForTest)
            {
                failPageMotionForTest = false;
                throw new ArgumentException("Synthetic page-motion failure after opacity started.");
            }
            pageAnimationCount++;
        }, error =>
        {
            pageMotionFailed = true;
            pageMotionFailure = $"{error.GetType().Name}: 0x{error.HResult:X8}";
            App.Instance?.LogPageMotionFailure(error);
        });
    }

    private void ResetPageMotion() => InteractionMotion.StopPage(PageContent);

    private void DisposeVisualSystem()
    {
        visualStopped = true;
        if (startupHomeFade is not null) HideStartupSurface();
        ResetPageMotion();
        LibraryView?.ReleaseContinueCover();
        DetailsPage?.ReleaseStageBeforeLeave();
        OnlineView?.Cancel();
        testPanel?.Probe.StopVisualFixture();
        materialPolicy?.Dispose();
        materialPolicy = null;
    }
}
