using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TheOrder.WinUI.Views;

internal static class PlaygroundAppearance
{
    private static ResourceDictionary? dictionary;
    private static volatile bool highContrast;
    internal static bool HighContrast => highContrast;
    internal static event Action? PolicyChanged;
    // The window already owns the OS accessibility observer. A notification
    // subscription failure must never change the meaning of high contrast.
    internal static void SetHighContrast(bool enabled)
    {
        if (highContrast == enabled) return;
        highContrast = enabled; PolicyChanged?.Invoke();
    }
    private static ResourceDictionary Dictionary => dictionary ??= CreateResources();
    private static readonly Uri ThemeSource = new("ms-appx:///Views/PlaygroundTheme.xaml");
    // Native control templates address these resources by key. Every alias in a palette
    // shares that palette’s brush, including system-bound high-contrast brushes.
    private static readonly (string Brush, string[] Controls)[] ControlBrushes =
    [
        ("PGSurfaceBrush", [
            "ButtonBackground", "FlyoutPresenterBackground",
            "MenuFlyoutPresenterBackground", "NumberBoxPopupBackground"]),
        ("PGTextBrush", [
            "ButtonForeground", "SubtleButtonForeground",
            "TextControlForeground", "TextControlButtonForeground",
            "MenuFlyoutItemForeground", "ToggleSwitchContentForeground",
            "ToggleSwitchHeaderForeground", "CheckBoxForegroundUnchecked",
            "CheckBoxCheckGlyphForegroundUnchecked", "CheckBoxForegroundChecked",
            "CheckBoxForegroundIndeterminate", "TextControlForegroundPointerOver",
            "ToggleSwitchContentForegroundPointerOver", "ToggleSwitchHeaderForegroundPointerOver",
            "CheckBoxForegroundUncheckedPointerOver", "CheckBoxCheckGlyphForegroundUncheckedPointerOver",
            "CheckBoxForegroundCheckedPointerOver", "CheckBoxForegroundIndeterminatePointerOver",
            "TextControlForegroundPressed", "ToggleSwitchContentForegroundPressed",
            "ToggleSwitchHeaderForegroundPressed", "CheckBoxForegroundUncheckedPressed",
            "CheckBoxCheckGlyphForegroundUncheckedPressed", "CheckBoxForegroundCheckedPressed",
            "CheckBoxForegroundIndeterminatePressed", "ListViewItemForeground",
            "TextControlForegroundFocused", "TextControlHeaderForeground",
            "MenuFlyoutPresenterForeground", "ContentDialogForeground"]),
        ("PGTransparentBrush", [
            "ButtonBorderBrush", "SubtleButtonBackground",
            "SubtleButtonBorderBrush", "AccentButtonBorderBrush",
            "TextControlBackground", "TextControlButtonBackground",
            "TextControlButtonBorderBrush", "MenuFlyoutItemBackground",
            "ToggleSwitchContainerBackground", "ToggleSwitchStrokeOn",
            "CheckBoxBackgroundUnchecked", "CheckBoxBorderBrushUnchecked",
            "CheckBoxCheckBackgroundFillUnchecked", "CheckBoxBackgroundChecked",
            "CheckBoxBorderBrushChecked", "CheckBoxCheckBackgroundStrokeChecked",
            "CheckBoxBackgroundIndeterminate", "CheckBoxBorderBrushIndeterminate",
            "CheckBoxCheckBackgroundStrokeIndeterminate", "ButtonBorderBrushPointerOver",
            "SubtleButtonBorderBrushPointerOver", "AccentButtonBorderBrushPointerOver",
            "TextControlBackgroundPointerOver", "TextControlButtonBorderBrushPointerOver",
            "ToggleSwitchContainerBackgroundPointerOver", "ToggleSwitchStrokeOnPointerOver",
            "CheckBoxBackgroundUncheckedPointerOver", "CheckBoxBorderBrushUncheckedPointerOver",
            "CheckBoxBackgroundCheckedPointerOver", "CheckBoxBorderBrushCheckedPointerOver",
            "CheckBoxCheckBackgroundStrokeCheckedPointerOver", "CheckBoxBackgroundIndeterminatePointerOver",
            "CheckBoxBorderBrushIndeterminatePointerOver", "CheckBoxCheckBackgroundStrokeIndeterminatePointerOver",
            "ButtonBorderBrushPressed", "SubtleButtonBorderBrushPressed",
            "AccentButtonBorderBrushPressed", "TextControlBackgroundPressed",
            "TextControlButtonBorderBrushPressed", "ToggleSwitchContainerBackgroundPressed",
            "ToggleSwitchStrokeOnPressed", "CheckBoxBackgroundUncheckedPressed",
            "CheckBoxBorderBrushUncheckedPressed", "CheckBoxBackgroundCheckedPressed",
            "CheckBoxBorderBrushCheckedPressed", "CheckBoxCheckBackgroundStrokeCheckedPressed",
            "CheckBoxBackgroundIndeterminatePressed", "CheckBoxBorderBrushIndeterminatePressed",
            "CheckBoxCheckBackgroundStrokeIndeterminatePressed", "ButtonBorderBrushDisabled",
            "SubtleButtonBorderBrushDisabled", "AccentButtonBorderBrushDisabled",
            "TextControlBackgroundDisabled", "TextControlButtonBackgroundDisabled",
            "TextControlButtonBorderBrushDisabled", "ToggleSwitchContainerBackgroundDisabled",
            "ToggleSwitchStrokeOnDisabled", "CheckBoxBackgroundUncheckedDisabled",
            "CheckBoxBorderBrushUncheckedDisabled", "CheckBoxBackgroundCheckedDisabled",
            "CheckBoxBorderBrushCheckedDisabled", "CheckBoxBackgroundIndeterminateDisabled",
            "CheckBoxBorderBrushIndeterminateDisabled", "ListViewItemBackground",
            "TextControlBackgroundFocused", "ContentDialogTopOverlay",
            "NumberBoxPopupSpinButtonBackground", "ListViewItemSelectionIndicatorBrush",
            "ListViewItemSelectionIndicatorPointerOverBrush", "ListViewItemSelectionIndicatorPressedBrush",
            "ListViewItemSelectionIndicatorDisabledBrush"]),
        ("PGPrimaryBrush", [
            "AccentButtonBackground", "ToggleSwitchFillOn",
            "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundFillIndeterminate"]),
        ("PGOnPrimaryBrush", [
            "AccentButtonForeground", "ToggleSwitchKnobFillOn",
            "CheckBoxCheckGlyphForegroundChecked", "CheckBoxCheckGlyphForegroundIndeterminate",
            "AccentButtonForegroundPointerOver", "ToggleSwitchKnobFillOnPointerOver",
            "CheckBoxCheckGlyphForegroundCheckedPointerOver", "CheckBoxCheckGlyphForegroundIndeterminatePointerOver",
            "AccentButtonForegroundPressed", "ToggleSwitchKnobFillOnPressed",
            "CheckBoxCheckGlyphForegroundCheckedPressed", "CheckBoxCheckGlyphForegroundIndeterminatePressed"]),
        ("PGInputBorderBrush", [
            "TextControlBorderBrush", "TextControlBorderBrushPointerOver",
            "TextControlBorderBrushPressed", "TextControlBorderBrushDisabled",
            "TextControlBorderBrushFocused"]),
        ("PGSecondaryBrush", [
            "TextControlPlaceholderForeground", "MenuFlyoutItemKeyboardAcceleratorTextForeground",
            "ToggleSwitchKnobFillOff", "CheckBoxCheckBackgroundStrokeUnchecked",
            "TextControlPlaceholderForegroundPointerOver", "ToggleSwitchKnobFillOffPointerOver",
            "CheckBoxCheckBackgroundStrokeUncheckedPointerOver", "TextControlPlaceholderForegroundPressed",
            "ToggleSwitchKnobFillOffPressed", "CheckBoxCheckBackgroundStrokeUncheckedPressed",
            "TextControlPlaceholderForegroundFocused", "TextControlButtonRevealGlyphForeground",
            "NumberBoxPopupIndicatorForeground"]),
        ("PGPressedBrush", [
            "ToggleSwitchFillOff", "ButtonBackgroundPressed",
            "SubtleButtonBackgroundPressed", "TextControlButtonBackgroundPressed",
            "MenuFlyoutItemBackgroundPressed", "ToggleSwitchFillOffPressed",
            "CheckBoxCheckBackgroundFillUncheckedPressed", "ListViewItemBackgroundPressed",
            "ListViewItemBackgroundSelectedPressed"]),
        ("PGBorderBrush", [
            "ToggleSwitchStrokeOff", "ToggleSwitchStrokeOffPointerOver",
            "ToggleSwitchStrokeOffPressed", "FlyoutBorderThemeBrush",
            "MenuFlyoutPresenterBorderBrush", "ContentDialogBorderBrush",
            "ContentDialogSeparatorBorderBrush", "NumberBoxPopupBorderBrush"]),
        ("PGHoverBrush", [
            "ButtonBackgroundPointerOver", "SubtleButtonBackgroundPointerOver",
            "TextControlButtonBackgroundPointerOver", "MenuFlyoutItemBackgroundPointerOver",
            "ToggleSwitchFillOffPointerOver", "CheckBoxCheckBackgroundFillUncheckedPointerOver",
            "ListViewItemBackgroundPointerOver", "ListViewItemBackgroundSelectedPointerOver"]),
        ("PGHoverTextBrush", [
            "ButtonForegroundPointerOver", "SubtleButtonForegroundPointerOver",
            "TextControlButtonForegroundPointerOver", "MenuFlyoutItemForegroundPointerOver",
            "MenuFlyoutItemKeyboardAcceleratorTextForegroundPointerOver", "ButtonForegroundPressed",
            "SubtleButtonForegroundPressed", "TextControlButtonForegroundPressed",
            "MenuFlyoutItemForegroundPressed", "MenuFlyoutItemKeyboardAcceleratorTextForegroundPressed",
            "ListViewItemForegroundPointerOver", "ListViewItemForegroundPressed",
            "ListViewItemForegroundSelected", "ListViewItemForegroundSelectedPointerOver",
            "ListViewItemForegroundSelectedPressed"]),
        ("PGPrimaryHoverBrush", [
            "AccentButtonBackgroundPointerOver", "ToggleSwitchFillOnPointerOver",
            "CheckBoxCheckBackgroundFillCheckedPointerOver", "CheckBoxCheckBackgroundFillIndeterminatePointerOver"]),
        ("PGPrimaryPressedBrush", [
            "AccentButtonBackgroundPressed", "ToggleSwitchFillOnPressed",
            "CheckBoxCheckBackgroundFillCheckedPressed", "CheckBoxCheckBackgroundFillIndeterminatePressed"]),
        ("PGDisabledSurfaceBrush", [
            "ButtonBackgroundDisabled", "SubtleButtonBackgroundDisabled",
            "AccentButtonBackgroundDisabled", "MenuFlyoutItemBackgroundDisabled",
            "ToggleSwitchFillOffDisabled", "ToggleSwitchFillOnDisabled",
            "CheckBoxCheckBackgroundFillUncheckedDisabled", "CheckBoxCheckBackgroundFillCheckedDisabled",
            "CheckBoxCheckBackgroundFillIndeterminateDisabled", "ListViewItemBackgroundDisabled",
            "ListViewItemBackgroundSelectedDisabled"]),
        ("PGDisabledTextBrush", [
            "ButtonForegroundDisabled", "SubtleButtonForegroundDisabled",
            "AccentButtonForegroundDisabled", "TextControlForegroundDisabled",
            "TextControlButtonForegroundDisabled", "TextControlPlaceholderForegroundDisabled",
            "MenuFlyoutItemForegroundDisabled", "MenuFlyoutItemKeyboardAcceleratorTextForegroundDisabled",
            "ToggleSwitchContentForegroundDisabled", "ToggleSwitchHeaderForegroundDisabled",
            "ToggleSwitchStrokeOffDisabled", "ToggleSwitchKnobFillOffDisabled",
            "ToggleSwitchKnobFillOnDisabled", "CheckBoxForegroundUncheckedDisabled",
            "CheckBoxCheckBackgroundStrokeUncheckedDisabled", "CheckBoxCheckGlyphForegroundUncheckedDisabled",
            "CheckBoxForegroundCheckedDisabled", "CheckBoxCheckBackgroundStrokeCheckedDisabled",
            "CheckBoxCheckGlyphForegroundCheckedDisabled", "CheckBoxForegroundIndeterminateDisabled",
            "CheckBoxCheckBackgroundStrokeIndeterminateDisabled", "CheckBoxCheckGlyphForegroundIndeterminateDisabled",
            "ListViewItemForegroundDisabled", "ListViewItemForegroundSelectedDisabled",
            "TextControlHeaderForegroundDisabled"]),
        ("PGSelectionBrush", [
            "ListViewItemBackgroundSelected"]),
        ("PGTextSelectionBrush", [
            "TextControlSelectionHighlightColor"]),
        ("PGPanelBrush", [
            "ContentDialogBackground"]),
        ("PGFocusBrush", [
            "ListViewItemFocusVisualPrimaryBrush", "ListViewItemFocusBorderBrush"]),
        ("PGCanvasBrush", [
            "ListViewItemFocusVisualSecondaryBrush", "ListViewItemFocusSecondaryBorderBrush"]),
    ];

    public static ResourceDictionary CreateResources()
    {
        var resources = new ResourceDictionary { Source = ThemeSource };
        foreach (var key in new[] { "Default", "Light", "HighContrast" })
        {
            var palette = (ResourceDictionary)resources.ThemeDictionaries[key];
            foreach (var (brushKey, controls) in ControlBrushes)
            {
                var brush = palette[brushKey];
                foreach (var control in controls) palette[control] = brush;
            }
        }
        return resources;
    }
    public static void Scope(FrameworkElement element)
    {
        if (!element.Resources.MergedDictionaries.Any(x => x.Source == ThemeSource)) element.Resources.MergedDictionaries.Add(CreateResources());
    }
    public static Style Style(string key) => (Style)Dictionary[key];
    public static void Apply(Control control, string key = "PGGhostButton") => control.Style = Style(key);
    public static Brush Brush(FrameworkElement element, string key)
    {
        string theme = highContrast ? "HighContrast" : ThemeFor(element) == ElementTheme.Light ? "Light" : "Default";
        try { return (Brush)((ResourceDictionary)Dictionary.ThemeDictionaries[theme])[key]; }
        catch
        {
            var current = (ResourceDictionary)Dictionary.ThemeDictionaries[theme];
            return (Brush)current[key is "PGTextBrush" or "PGSecondaryBrush" ? "PGTextBrush" : "PGCanvasBrush"];
        }
    }
    internal static ElementTheme ThemeFor(FrameworkElement element)
    {
        try
        {
            for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
                if (node is PlaygroundView view) return view.PaletteTheme;
        }
        catch { /* A detached row falls back to its own native theme. */ }
        return element.ActualTheme;
    }
    internal static string ColorOf(Brush? brush) => brush is SolidColorBrush solid
        ? $"#{solid.Color.A:X2}{solid.Color.R:X2}{solid.Color.G:X2}{solid.Color.B:X2}" : brush?.GetType().Name ?? "none";
    internal static object PaletteEvidence => new { highContrast,
        darkCanvas = PaletteColor("Default", "PGCanvasBrush"), lightCanvas = PaletteColor("Light", "PGCanvasBrush"),
        darkText = PaletteColor("Default", "PGTextBrush"), lightText = PaletteColor("Light", "PGTextBrush") };
    private static string PaletteColor(string theme, string key)
    { try { return ColorOf((Brush)((ResourceDictionary)Dictionary.ThemeDictionaries[theme])[key]); } catch { return "unavailable"; } }
    public static FontIcon Icon(string glyph, double size = 16) => new() { Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = size, IsTextScaleFactorEnabled = false };
    public static StackPanel IconLabel(string glyph, string text, double size = 13) => new() { Orientation = Orientation.Horizontal, Spacing = 8,
        Children = { Icon(glyph), new TextBlock { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center } } };
    public static void Tip(DependencyObject target, string text)
    { Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(target, text); ToolTipService.SetToolTip(target, text); }
}
