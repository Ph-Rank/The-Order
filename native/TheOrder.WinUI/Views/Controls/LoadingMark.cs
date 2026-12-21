using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TheOrder.WinUI.Views;

public sealed class LoadingMark : Grid
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(LoadingMark),
        new PropertyMetadata(false, (sender, _) => ((LoadingMark)sender).Refresh()));

    private readonly ProgressRing ring = new()
    {
        IsActive = false,
        Width = double.NaN, Height = double.NaN,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch
    };
    private readonly FontIcon waiting = new() { Glyph = "\uE917", Visibility = Visibility.Collapsed };

    public bool UseEmblem { get; set; }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public LoadingMark()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(ring, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(waiting, AccessibilityView.Raw);
        Loaded += (_, _) =>
        {
            if (UseEmblem)
                ActualThemeChanged += OnThemeChanged;
            else if (Children.Count == 0)
            {
                Children.Add(ring);
                Children.Add(waiting);
            }
            InteractionMotion.PolicyChanged += Refresh;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            InteractionMotion.PolicyChanged -= Refresh;
            if (UseEmblem)
            {
                ActualThemeChanged -= OnThemeChanged;
                Background = null;
            }
            else ring.IsActive = false;
        };
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Refresh());
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ProgressPeer(this);

    private void OnThemeChanged(FrameworkElement sender, object args) => Refresh();

    private void Refresh()
    {
        var active = IsLoaded && IsActive && Visibility == Visibility.Visible;
        var animate = active && InteractionMotion.Enabled && !InteractionMotion.HighContrast;
        if (UseEmblem)
        {
            Background = active ? new DiscoveryEmblemBrush(ActualTheme, animate, ShowStaticEmblem) : null;
            return;
        }
        ring.IsActive = animate;
        waiting.Visibility = VisibilityFor.When(active && !ring.IsActive);
        if (waiting.Visibility == Visibility.Visible)
            waiting.FontSize = ActualWidth > 20 ? 24 : 14;
    }

    private void ShowStaticEmblem(DiscoveryEmblemBrush failed)
    {
        if (Background != failed) return;
        var asset = ActualTheme == ElementTheme.Light ? "Brand.Light.png" : "Brand.Dark.png";
        Background = new ImageBrush { ImageSource = new BitmapImage(new($"ms-appx:///Assets/{asset}")), Stretch = Stretch.Uniform };
    }

    private sealed class ProgressPeer(LoadingMark owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;

        protected override bool IsControlElementCore() => owner.IsActive && base.IsControlElementCore();

        protected override bool IsContentElementCore() => owner.IsActive && base.IsContentElementCore();
    }
}
