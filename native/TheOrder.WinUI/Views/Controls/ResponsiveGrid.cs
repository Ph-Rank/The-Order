namespace TheOrder.WinUI.Views;

internal static class ResponsiveGrid
{
    public static readonly GridLength Star = new(1, GridUnitType.Star);

    public static void DefineColumns(this Grid grid, params ReadOnlySpan<GridLength> widths)
    {
        if (grid.ColumnDefinitions.Count != 0) grid.ColumnDefinitions.Clear();
        foreach (var width in widths) grid.ColumnDefinitions.Add(new() { Width = width });
    }

    public static void DefineRows(this Grid grid, params ReadOnlySpan<GridLength> heights)
    {
        if (grid.RowDefinitions.Count != 0) grid.RowDefinitions.Clear();
        foreach (var height in heights) grid.RowDefinitions.Add(new() { Height = height });
    }

    // Align a field with its action, even when the field has a header.
    public static Grid CommandRow(FrameworkElement field, Button action)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.DefineColumns(Star, GridLength.Auto);
        action.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(action, 1);
        row.Children.Add(field);
        row.Children.Add(action);
        return row;
    }

    // Keep a single tab order when neighbouring form fields need separate lines.
    public static Grid FieldRow(FrameworkElement first, FrameworkElement second, double leadingWidth = 0)
    {
        first.HorizontalAlignment = second.HorizontalAlignment = HorizontalAlignment.Stretch;
        var row = new Grid { ColumnSpacing = 16, RowSpacing = 10 };
        row.DefineColumns(leadingWidth > 0 ? new GridLength(leadingWidth) : Star, Star);
        row.DefineRows(GridLength.Auto, GridLength.Auto);
        row.Children.Add(first);
        Grid.SetColumn(second, 1);
        row.Children.Add(second);
        row.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 440;
            Grid.SetColumnSpan(first, stacked ? 2 : 1);
            second.StackTrailing(stacked, spanBoth: true);
        };
        return row;
    }

    // Keep the actual control (including its focus, draft and automation identity) when wrapping.
    public static void StackTrailing(this FrameworkElement trailing, bool stacked, bool spanBoth = false)
    {
        Grid.SetRow(trailing, stacked ? 1 : 0);
        Grid.SetColumn(trailing, stacked ? 0 : 1);
        if (spanBoth) Grid.SetColumnSpan(trailing, stacked ? 2 : 1);
    }
}
