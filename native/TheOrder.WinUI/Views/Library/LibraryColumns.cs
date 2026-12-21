namespace TheOrder.WinUI.Views;

// The header and each recycled row share a single definition of the list layout.
public sealed partial class LibraryColumns : Grid
{
    public LibraryColumns()
    {
        this.DefineColumns(new(42), ResponsiveGrid.Star, new(84), new(68), new(88), new(104));
        ColumnSpacing = 16;
        SizeChanged += (_, e) => Adjust(e.NewSize.Width);
    }

    internal void AlignSelection(bool selecting)
    {
        // The multiple-selection slot adds 28 DIPs to the row's 12 DIP padding.
        Padding = new Thickness(selecting ? 40 : 12, 0, 12, 0);
        Adjust(ActualWidth);
    }

    private void Adjust(double width)
    {
        bool compact = width - Padding.Left - Padding.Right < 560;
        if (width <= 0 || compact == (ColumnSpacing == 0)) return;
        ColumnSpacing = compact ? 0 : 16;
        for (int i = 2; i < ColumnDefinitions.Count; i++)
            ColumnDefinitions[i].MaxWidth = compact ? 0 : double.PositiveInfinity;
        foreach (FrameworkElement cell in Children)
        {
            int column = GetColumn(cell);
            if (column == 1) cell.Margin = compact ? new Thickness(16, 0, 0, 0) : new Thickness(0);
            if (column >= 2) cell.Visibility = VisibilityFor.When(!compact);
        }
        if (FindName("CompactMetadata") is TextBlock meta)
            meta.Visibility = VisibilityFor.When(compact);
    }
}
