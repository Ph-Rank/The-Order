using System.Text.Json;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace TheOrder.WinUI;

public sealed partial class MainWindow
{
    internal sealed partial class WindowProbe
    {
        private readonly Materials.MaterialTreeProbe bitmapTreeProbe = new(), staleTreeProbe = new();
        private string testAccent = "system";
        private string systemAccentAtStart = "UNAVAILABLE";

        private void ReadSystemAccentOnce()
        {
            try
            {
                var color = new UISettings().GetColorValue(UIColorType.Accent);
                systemAccentAtStart = $"{color.R:X2}{color.G:X2}{color.B:X2}";
            }
            catch (Exception) { }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        private bool MaterialWindowActive => GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(window);
        private readonly string[] accentTestKeys = ["AccentBrush", "SelectionBrush", "AccentButtonBackground",
            "AccentButtonBackgroundPointerOver", "AccentButtonBackgroundPressed", "AccentButtonForeground",
                "NavigationViewSelectionIndicatorForeground", "ToggleButtonBackgroundChecked",
                    "ToggleButtonBackgroundCheckedPointerOver", "ToggleButtonBackgroundCheckedPressed",
                        "ToggleButtonForegroundChecked", "ToggleButtonForegroundCheckedPointerOver",
                            "ToggleButtonForegroundCheckedPressed", "CheckBoxCheckBackgroundFillChecked",
                                "CheckBoxCheckBackgroundFillCheckedPointerOver",
                                    "CheckBoxCheckBackgroundFillCheckedPressed"];

        private void SetTestAccent(string value)
        {
            if (!VisualTestActive) throw new InvalidOperationException("Test capability required");
            var palette = new Dictionary<string, Color>
            {
                ["blue"] = Color.FromArgb(255, 0, 90, 200),
                ["green"] = Color.FromArgb(255, 0, 112, 80),
                ["red"] = Color.FromArgb(255, 184, 28, 45),
                ["purple"] = Color.FromArgb(255, 117, 50, 170),
                ["pink"] = Color.FromArgb(255, 195, 0, 108),
                ["pale"] = Color.FromArgb(255, 229, 215, 105),
                ["deep"] = Color.FromArgb(255, 39, 17, 63)
            };
            if (value != "system" && !palette.ContainsKey(value))
                throw new InvalidDataException("Unknown Test accent");
            var resources = Microsoft.UI.Xaml.Application.Current.Resources;
            foreach (var key in accentTestKeys) resources.Remove(key);
            testAccent = value;
            window.Navigation.Resources.Remove("NavigationViewSelectionIndicatorForeground");
            if (value == "system")
            {
                RefreshTestThemeResources();
                return;
            }
            if (!palette.TryGetValue(value, out var color))
                throw new InvalidDataException("Unknown Test accent");
            // Explicit app-only simulated input. Production uses WinUI theme resources.
            var foreground = RelativeLuminance(color) > .18
                ? Color.FromArgb(255, 0, 0, 0)
                : Color.FromArgb(255, 255, 255, 255);
            var semantic = AccessibleTestAccent(color, window.Root.ActualTheme == ElementTheme.Dark);
            window.Navigation.Resources["NavigationViewSelectionIndicatorForeground"] = new SolidColorBrush(semantic);
            foreach (var key in accentTestKeys)
                resources[key] = new SolidColorBrush(key is "AccentBrush" or "NavigationViewSelectionIndicatorForeground"
                    ? semantic
                    : key.Contains("Foreground") ? foreground : color)
                {
                    Opacity = key == "SelectionBrush" ? .14 : 1
                };
            RefreshTestThemeResources();
        }

        private void RefreshTestThemeResources()
        {
            var current = window.Root.RequestedTheme;
            window.Root.RequestedTheme = current == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
            window.Root.RequestedTheme = current;
        }

        private static double RelativeLuminance(Color c)
        {
            double Channel(byte b)
            {
                double v = b / 255d;
                return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
            }
            return .2126 * Channel(c.R) + .7152 * Channel(c.G) + .0722 * Channel(c.B);
        }

        private static Color AccessibleTestAccent(Color color, bool dark)
        {
            var background = dark ? Color.FromArgb(255, 36, 45, 46) : Color.FromArgb(255, 250, 251, 248);
            var original = color;
            for (var i = 0; i <= 20; i++)
            {
                var a = RelativeLuminance(color);
                var b = RelativeLuminance(background);
                if ((Math.Max(a, b) + .05) / (Math.Min(a, b) + .05) >= 4.5) return color;
                var t = (i + 1) / 20d;
                var target = dark ? 255 : 0;
                color = Color.FromArgb(255, (byte)Math.Round(original.R + (target - original.R) * t),
                    (byte)Math.Round(original.G + (target - original.G) * t),
                    (byte)Math.Round(original.B + (target - original.B) * t));
            }
            return color;
        }

        private object TestAccentEvidence() => new
        {
            source = "Windows UISettings at Test startup + dynamic WinUI ThemeResource",
            simulation = testAccent,
            systemRgbAtStart = systemAccentAtStart,
            polling = false
        };

        private static object MaterialManagedEvidence()
        {
            var gc = GC.GetGCMemoryInfo();
            return new
            {
                committedBytes = gc.TotalCommittedBytes,
                heapBytes = gc.HeapSizeBytes,
                totalAllocatedBytes = GC.GetTotalAllocatedBytes(false),
                collections = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) }
            };
        }

        private static int CountMaterialBitmaps(DependencyObject root)
        {
            var count = root is Microsoft.UI.Xaml.Controls.Image { Source: not null } ? 1 : 0;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                count += CountMaterialBitmaps(VisualTreeHelper.GetChild(root, i));
            return count;
        }

        private async Task MaterialReplayAsync(JsonElement value)
        {
            if (!VisualTestActive || value.ValueKind != JsonValueKind.Number)
                throw new InvalidDataException();
            var requestedStep = value.GetInt32();
            if (requestedStep < 0 || requestedStep > 100000) throw new InvalidDataException();
            var step = requestedStep % 48;
            // Profile is a frozen 384-item Test subset; no other content is admitted.
            if (step % 16 == 0)
            {
                await window.Navigate(TheOrder.Presentation.WorkspacePage.Library);
                await window.ViewModel.ChangeAppearanceAsync(window.ViewModel.Theme, step % 32 == 0 ? "grid" : "list");
                await window.LibraryView.PerformanceScrollAsync((step % 48) / 47d, (step / 16 * 128) % Math
                    .Max(1, window.ViewModel.Items.Count));
            }
            else if (step % 16 == 1 && window.ViewModel.Items.Count > 0)
                await window.Navigate(TheOrder.Presentation.WorkspacePage.Details,
                    window.ViewModel.Items[(step / 16 * 128 + 1) % window.ViewModel.Items.Count].Id);
            else
            {
                ShowGallery();
                gallery?.StepPattern(step % 2 == 0 ? 70 : 0);
                if (step == 44)
                {
                    window.SetVisualWindowVisible(false);
                    window.AppWindow.Hide();
                    await Task.Delay(200);
                    window.AppWindow.Show();
                    window.Activate();
                    window.SetVisualWindowVisible(true);
                }
            }
        }

        // Test-only: drives the same live-update path with a labelled simulated palette (no personalization change).
        private void SimulateSystemAccentEvent(string value)
        {
            if (!VisualTestActive) throw new InvalidOperationException("Test capability required");
            if (value == "system")
            {
                if (window.colorSettings is not null) window.OnSystemColorsChanged(window.colorSettings, new object());
                return;
            }
            Color baseColor = value switch
            {
                "green" => Color.FromArgb(255, 16, 124, 16),
                "purple" => Color.FromArgb(255, 136, 23, 152),
                "orange" => Color.FromArgb(255, 202, 80, 16),
                "red" => Color.FromArgb(255, 196, 43, 28),
                _ => throw new InvalidDataException("Unknown Test accent")
            };
            Color Mix(double t, byte target) =>
                Color.FromArgb(255, (byte)Math.Round(baseColor.R + (target - baseColor.R) * t),
                    (byte)Math.Round(baseColor.G + (target - baseColor.G) * t),
                    (byte)Math.Round(baseColor.B + (target - baseColor.B) * t));
            window.ApplyAccentPalette([baseColor, Mix(.25, 255), Mix(.5, 255), Mix(.75, 255), Mix(.25, 0),
                Mix(.5, 0), Mix(.75, 0)], "Test simulation · " + value);
        }

        private object ShellEvidence()
        {
            Color? accent = null;
            try
            {
                if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SystemAccentColor", out var value) &&
                    value is Color color)
                    accent = color;
            }
            catch (Exception) { }
            return new
            {
                selectedId = window.ViewModel.SelectedId,
                queryText = window.ViewModel.Query.Text,
                sort = window.ViewModel.Query.Sort,
                layout = window.ViewModel.Layout,
                titleBar = window.AppTitleBar.ActualHeight,
                captionTheme = window.AppWindow.TitleBar.PreferredTheme.ToString(),
                backEnabled = window.AppTitleBar.IsBackButtonEnabled,
                search = window.LibraryView.SearchLength,
                searchFocus = window.LibraryView.SearchFocus,
                paneMode = window.Navigation.DisplayMode.ToString(),
                paneOpen = window.Navigation.IsPaneOpen,
                titleBarHasExtraContent = window.TitleBarHasExtraContent,
                exitButtonPresent = false,
                window.accentEvents,
                window.accentSource,
                window.accentBrushUpdates,
                accentRgb = accent is { } a ? $"{a.R:X2}{a.G:X2}{a.B:X2}" : "framework",
                launchNotice = window.Games.LastNotice?.ToString(),
                diagnosticsToggle = panel.Enabled,
                compatibility = new
                {
                    hostVersion = window.windowCapabilities.HostVersion.ToString(),
                    minimumBuild = TheOrder.Platform.Windows.WindowsCompatibility.MinimumBuild,
                    window.windowCapabilities.Scenario,
                    window.customTitleBar,
                    window.windowCapabilities.CaptionTheme,
                    window.windowCapabilities.MonospaceFont,
                    micaSupported = window.windowCapabilities.Mica,
                    backdrop = window.windowBackdrop.UsingMica ? "Mica" : "Solid",
                    canvasVisible = window.OpaqueCanvas.Visibility == Visibility.Visible,
                    window.windowBackdrop.Failure,
                    window.chromeWarning
                }
            };
        }
    }
}
