namespace TheOrder.WinUI.Views;

public sealed partial class LocalDocumentReaderView
{
    internal object Evidence => new
    {
        files = choices.Select(f => f.Name).ToArray(),
        selected = files.OptionIndex,
        page,
        pages = reading.PageCount,
        status = status.Text,
        width = ActualWidth,
        height = ActualHeight,
        viewportWidth = scrolling.ViewportWidth,
        viewportHeight = scrolling.ViewportHeight,
        extentWidth = scrolling.ExtentWidth,
        extentHeight = scrolling.ExtentHeight,
        horizontalOffset = scrolling.HorizontalOffset,
        verticalOffset = scrolling.VerticalOffset,
        zoom,
        imageWidth = rendered?.ImageWidth ?? 0,
        imageHeight = rendered?.ImageHeight ?? 0,
        pageBounds = rendered?.Rgba is { Length: > 0 } ? new
        {
            x = pageImage.TransformToVisual(scrolling).TransformPoint(new(0, 0)).X,
            width = pageImage.ActualWidth,
            height = pageImage.ActualHeight
        } : null,
        blockViews = blocks.Children.Count,
        blocks = rendered?.Blocks.Select(b => new
        {
            b.Kind,
            b.Text,
            rows = b.Rows.IsDefault ? 0 : b.Rows.Length
        }).ToArray()
    };

    internal async Task PageForTestAsync(int index)
    {
        if (index < 0 || index >= reading.PageCount)
            throw new InvalidDataException();
        page = index;
        await LoadAsync();
    }

    internal void ZoomForTest(double value)
    {
        if (value is < .7 or > 3) throw new InvalidDataException();
        SetZoom(value);
    }

    internal void ScrollForTest(float progress)
    {
        scrolling.ChangeView(null, scrolling.ScrollableHeight * Math.Clamp(progress, 0, 1), null, true);
        Remember();
    }

    internal async Task FileForTestAsync(int index)
    {
        if (index < 0 || index >= choices.Length) throw new InvalidDataException();
        Remember();
        changing = true;
        files.OptionIndex = index;
        changing = false;
        page = 0;
        zoom = 1;
        await LoadAsync(restore: true);
    }
}
