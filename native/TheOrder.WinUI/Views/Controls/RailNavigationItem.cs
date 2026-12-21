using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace TheOrder.WinUI.Views;

// Keep WinUI's selection, keyboard, focus, accessibility and theme states. Only
// remove the stock leaf item's asymmetric icon/chevron space inside its surface.
[Microsoft.UI.Xaml.Markup.ContentProperty(Name = nameof(Graphic))]
public sealed class RailNavigationItem : NavigationViewItem
{
    internal const double DefaultHeight = 74;
    private readonly TextBlock caption = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly StackPanel face = new() { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };

    public string Caption
    {
        get => caption.Text;
        set
        {
            caption.Text = value;
            AutomationProperties.SetName(this, value);
        }
    }

    public UIElement Graphic
    {
        get;
        set
        {
            if (field is not null) face.Children.Remove(field);
            field = value;
            face.Children.Insert(0, value);
        }
    } = null!;

    public RailNavigationItem()
    {
        DefaultStyleKey = typeof(NavigationViewItem);
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Padding = new Thickness(0);
        Height = DefaultHeight;
        face.Children.Add(caption);
        Content = face;
        Loaded += (_, _) => CenterLeafContent();
        ActualThemeChanged += (_, _) => CenterLeafContent();
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        CenterLeafContent();
    }

    private void CenterLeafContent()
    {
        if (Icon is not null || MenuItems.Count != 0 || HasUnrealizedChildren
            || GetTemplateChild("NavigationViewItemPresenter") is not NavigationViewItemPresenter presenter)
            return;
        presenter.ApplyTemplate();
        if (VisualTree.Find<Microsoft.UI.Xaml.Shapes.Rectangle>(presenter, "SelectionIndicator") is { } indicator)
            indicator.Fill = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        if (VisualTree.Find<Grid>(presenter, "ContentGrid") is { } grid)
        {
            grid.Margin = new Thickness(0);
            grid.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        if (VisualTree.Find<Border>(presenter, "IconColumn") is { } icon)
        {
            icon.Width = 0;
            icon.Visibility = Visibility.Collapsed;
        }
        if (VisualTree.Find<ContentPresenter>(presenter, "ContentPresenter") is { } content)
        {
            content.Margin = new Thickness(4, 0, 4, 0);
            content.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
    }
}
