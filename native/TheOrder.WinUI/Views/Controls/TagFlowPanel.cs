using Windows.Foundation;

namespace TheOrder.WinUI.Views;

// Small, nonvirtualized metadata chips. Images and library cards keep their existing virtualization.
public sealed class TagFlowPanel : Panel
{
    // XAML ancestors can round the natural width to a physical pixel. Do not add
    // a line at arrange solely because that slot differs by a fraction of a DIP.
    private const double WrapTolerance = .5;

    public double HorizontalSpacing { get; set; }
    public double VerticalSpacing { get; set; }
    public double MaximumItemWidth { get; set; } = 260;
    // Text and links center within a chip row; independent multiline fact groups
    // instead align at their top so a tall engine list cannot lower a date.
    public bool CenterInlineItems { get; set; } = true;
    // Cards occupy a whole slot even if their title is short. Book results fill
    // a row; character cards retain their preferred width. Plain chips size to text.
    public double CardWidth { get; set; }
    public bool FillRow { get; set; }

    protected override Size MeasureOverride(Size availableSize) => LayoutItems(availableSize, measure: true);

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutItems(finalSize, measure: false);
        return finalSize;
    }

    private Size LayoutItems(Size available, bool measure)
    {
        double limit = available.Width;
        double slot = Math.Min(limit, CardWidth > 0 ? CardWidth : MaximumItemWidth);
        if (FillRow && CardWidth > 0 && double.IsFinite(limit))
        {
            var measured = measure ? limit : Math.Max(limit, DesiredSize.Width);
            var columns = Math.Max(1, Math.Floor((measured + HorizontalSpacing) / (CardWidth + HorizontalSpacing)));
            slot = (limit - HorizontalSpacing * (columns - 1)) / columns;
        }

        double x = 0, y = 0, row = 0, width = 0;
        List<(UIElement Child, double X, double Width, double Height)>? items = measure ? null : [];
        void FinishRow()
        {
            width = Math.Max(width, x);
            if (items is null) return;
            foreach (var item in items)
            {
                var offset = CenterInlineItems && (item.Child is TextBlock or HyperlinkButton)
                    ? (row - item.Height) / 2
                    : 0;
                item.Child.Arrange(new Rect(item.X, y + offset, Math.Min(item.Width, limit), item.Height));
            }
            items.Clear();
        }
        foreach (var child in Children)
        {
            if (measure) child.Measure(new Size(slot, available.Height));
            var size = child.DesiredSize;
            if (size.Width <= 0 || size.Height <= 0) continue;
            var w = CardWidth > 0 ? slot : size.Width;
            var gap = x > 0 ? HorizontalSpacing : 0;
            if (x > 0 && x + gap + w > limit + WrapTolerance)
            {
                FinishRow();
                y += row + VerticalSpacing;
                x = row = gap = 0;
            }
            x += gap;
            items?.Add((child, x, w, size.Height));
            x += w;
            row = Math.Max(row, size.Height);
        }
        FinishRow();
        return new Size(width, y + row);
    }
}
