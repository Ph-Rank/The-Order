using Microsoft.UI.Xaml.Media;
using TheOrder.Domain;
using TheOrder.Presentation;
using TheOrder.WinUI.Materials;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;

public sealed partial class MainWindow
{
    internal sealed partial class WindowProbe
    {
        private RefractionGallery? gallery;
        private bool requestedGlass;
        private ResourceDictionary? visualTokens;
        private string? visualScreen;

        internal void ApplyGalleryPolicy(bool visible) => gallery?.ApplyPolicy(visible);

        internal void LeaveGallery()
        {
            if (gallery is not null && ReferenceEquals(window.PageContent.Content, gallery))
                gallery.ReleaseBeforeLeave();
            visualScreen = null;
        }

        internal bool ShowTestPage(object? tag)
        {
            switch (tag)
            {
                case "visual-gallery": ShowGallery(); return true;
                case "visual-states": ShowSessionStateFixtures(); return true;
                default: return false;
            }
        }

        private void ShowGallery()
        {
            if (!VisualTestActive) return;
            gallery ??= new(window.materialPolicy, requestedGlass);
            window.DetailsPage.ReleaseStageBeforeLeave();
            window.PageContent.Content = gallery;
            visualScreen = "VisualGallery";
            window.ApplyMaterialPolicy();
        }

        private static (string Glyph, string BrushKey) SessionVisualFacts(NativeSession native,
            SessionTracking tracking, SessionTiming timing)
        {
            if (native.Lifecycle == SessionLifecycle.Completed) return ("\uE73E", "SuccessTextBrush");
            if (native.Lifecycle == SessionLifecycle.Incomplete) return ("\uE783", "WarningTextBrush");
            if (native.Lifecycle == SessionLifecycle.RecoveryPending)
                return ("\uE777", "RecoveryTextBrush");
            if (native.UserPaused) return ("\uE769", "WarningTextBrush");
            if (tracking != SessionTracking.LaunchScope) return ("\uE7BA", "WarningTextBrush");
            return timing == SessionTiming.Running ? ("\uE768", "SuccessTextBrush") : ("\uE823", "TextSecondaryBrush");
        }

        private Brush ResolveSessionBrush(string key, Brush fallback)
        {
            // Resolve only our dictionary, never materialize lazy system resources.
            var resources = Microsoft.UI.Xaml.Application.Current.Resources;
            if (visualTokens is null)
            {
                foreach (var dictionary in resources.MergedDictionaries)
                    if (dictionary.Source?.ToString().EndsWith("Resources/DesignTokens.xaml",
                        StringComparison.OrdinalIgnoreCase) == true)
                    {
                        visualTokens = dictionary;
                        break;
                    }
            }
            var theme = window.materialPolicy?.HighContrast == true ? "HighContrast" : window.Root.ActualTheme.ToString();
            if (visualTokens?.ThemeDictionaries.TryGetValue(theme, out var value) == true &&
                value is ResourceDictionary tokens
                && tokens.TryGetValue(key, out var brush) && brush is Brush result)
                return result;
            return fallback;
        }

        private void ShowSessionStateFixtures()
        {
            if (!VisualTestActive) return;
            var stack = new StackPanel { Padding = new Thickness(28, 20, 28, 20), Spacing = 12 };
            TextBlock Text(string text, string style) => new()
            {
                Text = text,
                Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources[style]
            };
            stack.Children.Add(Text("会话状态 · 合成展示", "PageTitleStyle"));
            stack.Children.Add(Text("仅验证现有 SessionPresentation 的文字、图标与层级。没有启动游戏、写入会话或累计时长。", "SecondaryTextStyle"));
            var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
            var native = new NativeSession(1, "visual-00", "synthetic", now, now, null, now.AddHours(1),
                3600 * NativeSession.TicksPerSecond,
                SessionLifecycle.Open, null, false, 1, Guid.Parse("b6cd8182-046b-420e-924c-ed6c93922207"),
                new(0, null), null);
            var states = new[] {
                ("Active", native, SessionTracking.LaunchScope, SessionTiming.Running),
                ("Paused", native with { UserPaused = true }, SessionTracking.LaunchScope, SessionTiming.Stopped),
                ("TrackingLimited", native, SessionTracking.CurrentProcessOnly, SessionTiming.Running),
                ("RecoveryPending", native with
                {
                    Lifecycle = SessionLifecycle.RecoveryPending,
                    Reason = SessionReason.ManagerExit
                }, SessionTracking.Unknown, SessionTiming.Stopped),
                ("Incomplete", native with
                {
                    Lifecycle = SessionLifecycle.Incomplete,
                    Reason = SessionReason.UserStoppedObservation
                }, SessionTracking.Detached, SessionTiming.Stopped),
                ("Completed", native with
                {
                    Lifecycle = SessionLifecycle.Completed,
                    Reason = SessionReason.ExitConfirmed,
                    EndedAtUtc = now.AddHours(1),
                    RecoveryToken = null
                }, SessionTracking.Detached, SessionTiming.Stopped)
            };
            foreach (var (label, record, tracking, timing) in states)
            {
                var presentation = SessionPresentation.From(new(record.Project("visual-fixture"), tracking,
                    timing, true, record.Accumulated100ns, null, null), null, true);
                var body = new StackPanel { Spacing = 4 };
                body.Children.Add(Text(label + " · Test fixture", "MetadataTextStyle"));
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                var facts = SessionVisualFacts(record, tracking, timing);
                var state = Text(presentation.State, "BodyTextStyle");
                var brush = ResolveSessionBrush(facts.BrushKey, state.Foreground);
                line.Children.Add(new FontIcon { Glyph = facts.Glyph, FontSize = 18, Foreground = brush });
                state.Foreground = brush;
                line.Children.Add(state);
                body.Children.Add(line);
                body.Children.Add(Text(presentation.Duration, "MetadataTextStyle"));
                stack.Children.Add(new Border
                {
                    Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SurfaceStyle"],
                    Padding = new Thickness(16),
                    Child = body
                });
            }
            LeaveGallery();
            window.DetailsPage.ReleaseStageBeforeLeave();
            window.PageContent.Content = new ScrollViewer
            {
                Content = stack,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            visualScreen = "SessionStateFixtures";
        }
    }
}
