using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using TheOrder.Presentation;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using TheOrder.WinUI.Startup;
using TheOrder.WinUI.Materials;

namespace TheOrder.WinUI;

// Window caption, Mica, shell shortcuts and live Windows accent updates.
public sealed partial class MainWindow
{
    private MicaBackdrop? mica;
    private ElementTheme? micaTheme;
    private readonly WindowCapabilities windowCapabilities = WindowCapabilities.Detect();
    private readonly WindowBackdropState windowBackdrop = new();
    private bool customTitleBar;
    private TitleBarTheme? appliedCaptionTheme;
    private string? chromeWarning;
    private UISettings? colorSettings;
    private long accentEvents;
    private string accentSource = "Windows theme resources (startup)";

    private void InitializeWindowChrome()
    {
        // Windows App SDK backports customized title bars to Win10. If the host
        // rejects customization, retain the real system caption and its controls;
        // the XAML title-bar content stays available as an in-window command row.
        if (windowCapabilities.CustomTitleBar)
        {
            try
            {
                ExtendsContentIntoTitleBar = true;
                SetTitleBar(AppTitleBar);
                AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
                customTitleBar = true;
            }
            catch (Exception exception)
            {
                chromeWarning = exception.GetType().Name;
            }
        }
        if (!customTitleBar)
        {
            ExtendsContentIntoTitleBar = false;
            SetTitleBar(null);
        }
    }

    private void InitializeShellInput(bool diagnostics)
    {
        void Accelerator(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) =>
            {
                args.Handled = true;
                if (CanNavigate) action();
            };
            Root.KeyboardAccelerators.Add(accelerator);
        }
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Accelerator(VirtualKey.F, VirtualKeyModifiers.Control, () =>
        {
            if (ViewModel.Page == WorkspacePage.Library)
                LibraryView.OpenSearch();
            else if (ViewModel.Page == WorkspacePage.Online) OnlineView.FocusSearch();
        });
        Accelerator(VirtualKey.Left, VirtualKeyModifiers.Menu, () => _ = GoBackAsync());
        Accelerator(VirtualKey.GoBack, VirtualKeyModifiers.None, () => _ = GoBackAsync());
        if (diagnostics && testPanel is not null)
            Accelerator(VirtualKey.D, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift,
                       () => testPanel.Visibility = testPanel.Visibility == Visibility.Visible
                           ? Visibility.Collapsed
                           : Visibility.Visible);
        // Mouse back button (XButton1) goes back like Alt+Left.
        Root.PointerPressed += (_, args) =>
        {
            if (CanNavigate && args.GetCurrentPoint(Root).Properties.IsXButton1Pressed)
            {
                args.Handled = true;
                _ = GoBackAsync();
            }
        };
        Root.ActualThemeChanged += OnCaptionThemeChanged;
        RefreshCaptionTheme();
        try
        {
            colorSettings = materialPolicy?.Colors;
            if (colorSettings is not null)
                colorSettings.ColorValuesChanged += OnSystemColorsChanged;
            else accentSource = "UISettings unavailable; startup theme resources";
        }
        catch (Exception)
        {
            colorSettings = null;
            accentSource = "UISettings unavailable; startup theme resources";
        }
    }

    private void DisposeShellInput()
    {
        Root.ActualThemeChanged -= OnCaptionThemeChanged;
        if (colorSettings is not null)
        {
            colorSettings.ColorValuesChanged -= OnSystemColorsChanged;
            colorSettings = null;
        }
    }

    private void OnCaptionThemeChanged(FrameworkElement sender, object args)
    {
        RefreshCaptionTheme();
        if (!visualStopped && materialPolicy is { } policy) ApplyBackdrop(policy.EffectsAllowed);
    }

    private void RefreshCaptionTheme(bool? sampledHighContrast = null)
    {
        if (visualStopped) return;
        bool highContrast = sampledHighContrast ?? (materialPolicy?.HighContrast == true);
        // The OS owns caption glyphs. Legacy can retain a light caption after
        // leaving a contrast theme, even while XAML has returned to Dark.
        // Let contrast themes use the system palette, then explicitly restore
        // the live XAML theme instead of a stale OS/RequestedTheme default.
        try
        {
            // Win10's system caption colors are OS-owned; do not assume that
            // AppWindow color customization behaves like Win11. HC is OS-owned too.
            var caption = !windowCapabilities.CaptionTheme || highContrast
                ? TitleBarTheme.Legacy
                : Root.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
            if (appliedCaptionTheme != caption)
            {
                AppWindow.TitleBar.PreferredTheme = caption;
                appliedCaptionTheme = caption;
            }
        }
        catch (Exception exception)
        {
            chromeWarning ??= exception.GetType().Name;
        }
        // TitleBar's BitmapIcon visual retained its initial foreground in a real
        // Light-theme check. Explicit black/light pixels avoid that copy boundary.
        var dark = Root.ActualTheme == ElementTheme.Dark;
        try
        {
            if (highContrast && colorSettings is not null)
            {
                var foreground = colorSettings.GetColorValue(UIColorType.Foreground);
                dark = (foreground.R * 299 + foreground.G * 587 + foreground.B * 114) >= 128000;
            }
        }
        catch (Exception) { /* Keep the live theme's contrasting silhouette. */ }
        var asset = dark ? "Brand.Dark.png" : "Brand.Light.png";
        if (AppTitleBar.IconSource is not ImageIconSource brand ||
            brand.ImageSource is not Microsoft.UI.Xaml.Media.Imaging.BitmapImage image
            || !image.UriSource.AbsoluteUri.EndsWith(asset, StringComparison.Ordinal))
            AppTitleBar.IconSource = new ImageIconSource
            {
                ImageSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/" + asset))
            };
    }

    private bool TitleBarHasExtraContent => AppTitleBar.Content is not null
        || AppTitleBar.LeftHeader is not null || AppTitleBar.RightHeader is not null
        || !string.IsNullOrEmpty(AppTitleBar.Subtitle);

    private void ApplyBackdrop(bool translucent)
    {
        windowBackdrop.Apply(translucent, windowCapabilities.Mica, () =>
        {
            if (windowCapabilities.Scenario == "mica-attachment-failure-simulation")
                throw new InvalidOperationException("TestMicaAttachmentFailure");
            if (micaTheme != Root.ActualTheme)
            {
                // Start the new backdrop with the new theme in the same frame as the XAML resources.
                // Retinting an attached backdrop can briefly leave the new foreground on the old tint.
                micaTheme = Root.ActualTheme;
                mica = new MicaBackdrop();
            }
            mica ??= new MicaBackdrop();
            if (!ReferenceEquals(SystemBackdrop, mica)) SystemBackdrop = mica;
            OpaqueCanvas.Visibility = Visibility.Collapsed;
        }, () =>
        {
            // Show the canvas before detaching a rejected material. A failed detach
            // still leaves a readable, theme-correct surface, including the first frame.
            OpaqueCanvas.Visibility = Visibility.Visible;
            try
            {
                if (SystemBackdrop is not null) SystemBackdrop = null;
            }
            catch (Exception exception)
            {
                chromeWarning ??= exception.GetType().Name;
            }
        });
    }

    // Live accent: WinUI resolves SystemAccentColor* once per process. On a Windows personalization change
    // the same names are refreshed at application scope and theme resources are re-resolved.
    private void OnSystemColorsChanged(UISettings sender, object args)
    {
        Color[] palette;
        try
        {
            palette = [sender.GetColorValue(UIColorType.Accent), sender.GetColorValue(UIColorType.AccentLight1),
                sender.GetColorValue(UIColorType.AccentLight2), sender.GetColorValue(UIColorType.AccentLight3),
            sender.GetColorValue(UIColorType.AccentDark1), sender.GetColorValue(UIColorType.AccentDark2),
                sender.GetColorValue(UIColorType.AccentDark3)];
        }
        catch (Exception)
        {
            return;
        }
        DispatcherQueue.TryEnqueue(() => ApplyAccentPalette(palette, "Windows UISettings.ColorValuesChanged"));
    }

    private static readonly string[] accentKeys = ["SystemAccentColor", "SystemAccentColorLight1",
        "SystemAccentColorLight2", "SystemAccentColorLight3", "SystemAccentColorDark1",
            "SystemAccentColorDark2", "SystemAccentColorDark3"];

    private void ApplyAccentPalette(Color[] palette, string source)
    {
        if (visualStopped) return;
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        var changed = false;
        for (var i = 0; i < accentKeys.Length; i++)
        {
            if (resources.TryGetValue(accentKeys[i], out var current) && current is Color existing &&
                existing == palette[i])
                continue;
            resources[accentKeys[i]] = palette[i];
            changed = true;
        }
        accentEvents++;
        accentSource = source;
        if (changed) UpdateAccentBrushes(palette);
    }

    // Fluent accent brushes are shared instances (control styles alias them via StaticResource), so updating their
    // colours in the Light and Dark dictionaries reaches every control. Shades follow the Fluent theme mapping.
    private static readonly (string Key, int Light, int Dark)[] accentBrushes =
    [
        ("AccentFillColorDefaultBrush", 4, 2), ("AccentFillColorSecondaryBrush", 4, 2),
            ("AccentFillColorTertiaryBrush", 4, 2),
        ("AccentTextFillColorPrimaryBrush", 5, 3), ("AccentTextFillColorSecondaryBrush", 6, 3),
            ("AccentTextFillColorTertiaryBrush", 4, 2),
        ("AccentFillColorSelectedTextBackgroundBrush", 0, 0),
        ("AccentBrush", 5, 3), ("AccentFillBrush", 4, 2), ("SelectionBrush", 4, 2)
    ];

    private void UpdateAccentBrushes(Color[] palette)
    {
        var updated = 0;
        foreach (var dictionary in Microsoft.UI.Xaml.Application.Current.Resources.MergedDictionaries)
            // WinUI keys its dark theme dictionary "Default"; app dictionaries use "Dark".
            foreach (var theme in new[] { "Light", "Dark", "Default" })
            {
                if (!dictionary.ThemeDictionaries.TryGetValue(theme, out var value) ||
                    value is not ResourceDictionary themed)
                    continue;
                foreach (var (key, light, dark) in accentBrushes)
                    if (themed.TryGetValue(key, out var brush) && brush is SolidColorBrush solid)
                    {
                        solid.Color = palette[theme == "Light" ? light : dark];
                        updated++;
                    }
            }
        accentBrushUpdates = updated;
    }

    private int accentBrushUpdates;
}
