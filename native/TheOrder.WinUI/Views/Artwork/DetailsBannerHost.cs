using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace TheOrder.WinUI.Views;

// Measure the artwork at its final size while exposing only the current
// viewport height to the details column.
public sealed class DetailsBannerHost : Panel
{
    private readonly RectangleGeometry viewport = new();
    private bool usePreviewHeight = true;

    public DetailsBannerHost() => Clip = viewport;

    internal bool UsePreviewHeight
    {
        get => usePreviewHeight;
        set
        {
            if (usePreviewHeight == value) return;
            usePreviewHeight = value;
            InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count != 2) return default;
        var frame = Children[0];
        var preview = Children[1];
        var constraint = new Size(availableSize.Width, double.PositiveInfinity);
        frame.Measure(constraint);
        preview.Measure(constraint);
        return new Size(Math.Max(frame.DesiredSize.Width, preview.DesiredSize.Width),
            UsePreviewHeight ? preview.DesiredSize.Height : frame.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var bounds = new Rect(0, 0, finalSize.Width, finalSize.Height);
        viewport.Rect = bounds;
        if (Children.Count == 2)
        {
            var frameHeight = Children[0].DesiredSize.Height;
            Children[0].Arrange(new Rect(0, 0, finalSize.Width, frameHeight));
            // Both layers meet the same moving clip. A rounded preview that ended
            // at the clip would expose two bright wedges of artwork underneath.
            Children[1].Arrange(new Rect(0, 0, finalSize.Width, Math.Max(finalSize.Height, frameHeight)));
        }
        return finalSize;
    }
}
