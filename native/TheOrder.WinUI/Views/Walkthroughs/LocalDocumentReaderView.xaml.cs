using System.Collections.Immutable;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TheOrder.Platform.Windows;
using Windows.Graphics.Imaging;
using Windows.System;

namespace TheOrder.WinUI.Views;

public sealed partial class LocalDocumentReaderView : Grid, IDisposable
{
    private readonly WindowsWalkthroughSessions guides;
    private readonly LocalDocumentSession reading;
    private readonly string? gameId;
    private readonly int channel;
    private readonly CancellationTokenSource lifetime = new();
    private ImmutableArray<LocalReadingFile> choices = [];
    private int page;
    private int revision;
    private double zoom = 1;
    private ReadingPage? rendered;
    private LocalReadingFile? shownFile;
    private bool changing;
    private bool restoring;
    private bool disposed;
    private int edgeWheel;

    private bool IsPdf => string.Equals(Path.GetExtension(shownFile?.Name), ".pdf", StringComparison.OrdinalIgnoreCase);

    public LocalDocumentReaderView(WindowsWalkthroughSessions guides, string? gameId = null,
        int channel = OverlayChannel.Local)
    {
        this.guides = guides;
        this.gameId = gameId;
        this.channel = channel;
        reading = guides.CreateDocumentReader();
        InitializeComponent();

        previous.Click += async (_, _) => await TurnAsync(-1);
        next.Click += async (_, _) => await TurnAsync(1);
        zoomOut.Click += (_, _) => SetZoom(zoom / 1.2);
        zoomIn.Click += (_, _) => SetZoom(zoom * 1.2);
        fit.Click += (_, _) => SetZoom(1);
        pageChooser.Click += (_, _) => ChoosePage();
        files.OptionChanged += async (_, _) =>
        {
            if (changing) return;
            Remember();
            page = 0;
            zoom = 1;
            await LoadAsync(restore: true);
        };

        SizeChanged += (_, _) => ArrangeToolbar();
        ArrangeToolbar();
        scrolling.SizeChanged += (_, _) => SizePage();
        scrolling.ViewChanged += (_, _) => Remember();
        AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
        KeyDown += OnNavigationKey;
    }

    private void ArrangeToolbar()
    {
        bool narrow = ActualWidth < 640;
        SetColumnSpan(fileTools, narrow || choices.IsEmpty ? 2 : 1);
        pageTools.StackTrailing(narrow, spanBoth: true);
        pageTools.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private static Flyout Menu(UIElement body) => new()
    {
        Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
        ShouldConstrainToRootBounds = true,
        FlyoutPresenterStyle = (Style)Microsoft.UI.Xaml.Application.Current.Resources["OrderDropDownPanelStyle"],
        Content = body
    };

    public void SetFileManagement(FrameworkElement management)
    {
        fileActions.Flyout = Menu(new ScrollViewer
        {
            Content = management,
            MaxHeight = 360,
            MaxWidth = 470,
            Padding = new(2),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        AutomationProperties.SetName(fileActions, "添加或管理阅读文件");
    }

    private void ChoosePage()
    {
        if (reading.PageCount == 0) return;
        var number = new NumberBox
        {
            Header = "前往页码",
            Minimum = 1,
            Maximum = reading.PageCount,
            Value = page + 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Width = 190
        };
        var go = new Button { Content = "前往", MinHeight = 30, Padding = new(9, 4, 9, 4) };
        var flyout = Menu(new StackPanel { Spacing = 10, Children = { number, go } });
        go.Click += async (_, _) =>
        {
            if (!double.IsFinite(number.Value) || reading.PageCount == 0) return;
            Remember();
            page = Math.Clamp((int)number.Value - 1, 0, reading.PageCount - 1);
            flyout.Hide();
            await LoadAsync();
        };
        flyout.ShowAt(pageChooser);
    }

    private void SetZoom(double value)
    {
        zoom = Math.Clamp(value, .7, 3);
        RenderPage();
    }

    private bool AtEdge(bool forward) => forward
        ? scrolling.VerticalOffset >= scrolling.ScrollableHeight - 1
        : scrolling.VerticalOffset <= 1;

    private async void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (rendered is null || restoring || reading.PageCount == 0 || IsPdf) return;
        bool forward = e.GetCurrentPoint(scrolling).Properties.MouseWheelDelta < 0;
        edgeWheel = AtEdge(forward) ? edgeWheel + 1 : 0;
        if (edgeWheel < 2) return;
        edgeWheel = 0;
        await TurnAsync(forward ? 1 : -1, continuous: true);
    }

    private async void OnNavigationKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox or NumberBox or SelectedFirstComboBox ||
            Keyboard.IsDown(VirtualKey.Control) || Keyboard.IsDown(VirtualKey.Shift))
            return;
        if (e.Key is VirtualKey.Left or VirtualKey.Right)
        {
            e.Handled = true;
            await TurnAsync(e.Key == VirtualKey.Right ? 1 : -1);
            return;
        }
        if (e.Key is not (VirtualKey.PageDown or VirtualKey.PageUp)) return;
        e.Handled = true;
        bool forward = e.Key == VirtualKey.PageDown;
        int direction = forward ? 1 : -1;
        if (AtEdge(forward))
            await TurnAsync(direction, continuous: true);
        else
        {
            double offset = scrolling.VerticalOffset + direction * scrolling.ViewportHeight * .85;
            scrolling.ChangeView(null, Math.Clamp(offset, 0, scrolling.ScrollableHeight), null);
        }
    }

    public async Task SetFilesAsync(ImmutableArray<LocalReadingFile> values, string? selected = null, bool load = true)
    {
        Remember();
        changing = true;
        if (gameId is not null) selected ??= guides.LastReadingFile(gameId, channel, values);
        choices = values;
        bool empty = values.IsEmpty;
        emptyReading.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        pageTools.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        SetRow(readerHint, empty ? 2 : 1);
        readerHint.VerticalAlignment = empty ? VerticalAlignment.Center : VerticalAlignment.Top;
        status.TextAlignment = empty ? TextAlignment.Center : TextAlignment.Left;
        ArrangeToolbar();
        files.OptionsSource = values.Select(value => value.Name).ToArray();
        int index = selected is null ? 0 : SelectedFirstComboBox.FindOption(values, v => v.Path == selected);
        files.OptionIndex = values.IsEmpty ? -1 : Math.Max(0, index);
        changing = false;
        page = 0;
        revision++;
        ClearPage();
        status.Text = "选择文件后可只读阅读。";
        position.Text = "";
        if (load) await LoadAsync(restore: true);
    }

    public Task EnsureReadingAsync() => rendered is null ? LoadAsync(restore: true) : Task.CompletedTask;

    public void Remember()
    {
        if (rendered is null || shownFile is null || restoring || gameId is null) return;
        float progress = scrolling.ScrollableHeight > 0
            ? (float)(scrolling.VerticalOffset / scrolling.ScrollableHeight)
            : 0;
        guides.RememberReadingPosition(gameId, channel, shownFile.Path, page, progress, (float)zoom, touch: false);
    }

    private async Task TurnAsync(int direction, bool continuous = false)
    {
        if (restoring || page + direction < 0 || page + direction >= reading.PageCount)
            return;
        Remember();
        page += direction;
        await LoadAsync(fraction: continuous && direction < 0 ? 1 : 0);
    }

    private async Task LoadAsync(bool restore = false, float fraction = 0)
    {
        int expected = ++revision;
        var selected = files.OptionIndex;
        if (disposed) return;
        if (selected < 0 || selected >= choices.Length)
        {
            ClearPage();
            restoring = false;
            status.Visibility = Visibility.Visible;
            status.Text = "在上方的“文件”菜单中添加攻略或说明。";
            position.Text = "";
            return;
        }
        var file = choices[selected];
        int targetPage = page;
        status.Text = "正在读取…";
        restoring = true;
        if (rendered is null || shownFile?.Path != file.Path)
        {
            ClearPage();
            position.Text = "";
            status.Visibility = Visibility.Visible;
        }
        try
        {
            using var lease = await reading.EnterAsync(lifetime.Token);
            if (disposed || expected != revision) return;
            var document = await reading.OpenAsync(file, lifetime.Token);
            if (disposed || expected != revision) return;
            var saved = restore && gameId is not null ? guides.ReadingPosition(gameId, channel, file.Path) : null;
            if (saved is not null)
            {
                targetPage = Math.Clamp(saved.Page, 0, document.PageCount - 1);
                zoom = Math.Clamp(saved.Zoom, .7, 3);
                fraction = saved.Progress;
            }
            var result = await document.PageAsync(targetPage, lifetime.Token);
            if (disposed || expected != revision) return;
            var source = result.Rgba is { Length: > 0 } pixels
                ? await CreateImageAsync(pixels, result.ImageWidth, result.ImageHeight)
                : null;
            if (disposed || expected != revision) return;
            pageImage.Source = source;
            restoring = true;
            page = targetPage;
            rendered = result;
            shownFile = file;
            position.Text = $"{targetPage + 1} / {document.PageCount}";
            status.Text = document.Notice;
            status.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(files, document.Notice);
            RenderPage();
            scrolling.UpdateLayout();
            scrolling.ChangeView(0, scrolling.ScrollableHeight * fraction, null, true);
            restoring = false;
            if (gameId is not null)
                guides.RememberReadingPosition(gameId, channel, file.Path, page, fraction, (float)zoom, touch: true);
            InteractionMotion.RevealContent(content, .7f);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!disposed && expected == revision)
            {
                ClearPage();
                status.Visibility = Visibility.Visible;
                status.Text = error is InvalidDataException ? error.Message : "文件无法读取，可能已移动、已加密或格式损坏。原文件保持不变。";
            }
        }
        finally
        {
            if (expected == revision) restoring = false;
        }
    }

    private void ClearPage()
    {
        rendered = null;
        pageImage.Source = null;
        pageImage.Visibility = Visibility.Collapsed;
        blocks.Children.Clear();
    }

    private void RenderPage()
    {
        if (disposed || rendered is null) return;
        var alignment = IsPdf ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        scrolling.HorizontalContentAlignment = alignment;
        content.HorizontalAlignment = alignment;
        content.Padding = IsPdf ? new(14, 8, 14, 24) : new(12, 8, 16, 24);
        pageImage.Visibility = pageImage.Source is null ? Visibility.Collapsed : Visibility.Visible;
        blocks.Visibility = rendered.Blocks.IsEmpty ? Visibility.Collapsed : Visibility.Visible;

        blocks.Children.Clear();
        foreach (var block in rendered.Blocks)
        {
            if (block.Kind == "space")
            {
                blocks.Children.Add(new Border { Height = 4 });
                continue;
            }

            if (block.Kind == "table")
            {
                blocks.Children.Add(Text(block.Text, 12));
                AddTable(block.Rows);
                continue;
            }

            blocks.Children.Add(Text(block.Text, block.Kind == "heading" ? 18 : 14));
        }
        SizePage();
    }

    // Resizing must not rebuild selectable text or append blocks during layout.
    private void SizePage()
    {
        if (disposed || rendered is null) return;
        double width = Math.Clamp(scrolling.ActualWidth - 36, 160, 760);
        double pageWidth = width * zoom;
        if (pageImage.Source is not null)
        {
            if (IsPdf)
                width = Math.Min(width, Math.Max(1, scrolling.ActualHeight - 40) * rendered.ImageWidth / rendered.ImageHeight);
            pageImage.Width = width * zoom;
            pageImage.Height = width * zoom * rendered.ImageHeight / rendered.ImageWidth;
            pageWidth = pageImage.Width + content.Padding.Left + content.Padding.Right;
        }

        foreach (var table in blocks.Children.OfType<Grid>())
        {
            int columns = table.ColumnDefinitions.Count;
            if (columns == 0) continue;
            double cellWidth = Math.Max(125, width / columns) * zoom;
            foreach (var column in table.ColumnDefinitions) column.Width = new(cellWidth);
            pageWidth = Math.Max(pageWidth, columns * cellWidth);
        }
        content.Width = pageWidth;
    }

    private void AddTable(ImmutableArray<ImmutableArray<string>> rows)
    {
        if (rows.IsDefaultOrEmpty) return;
        var table = new Grid();
        int columns = rows.Max(row => row.Length);
        for (int column = 0; column < columns; column++)
            table.ColumnDefinitions.Add(new());

        var divider = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["DividerBrush"];
        for (int row = 0; row < rows.Length; row++)
        {
            table.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (int column = 0; column < rows[row].Length; column++)
            {
                var cell = new Border
                {
                    Child = Text(rows[row][column], 14),
                    Padding = new(8),
                    BorderThickness = new(0, 0, 1, 1),
                    BorderBrush = divider
                };
                SetRow(cell, row);
                SetColumn(cell, column);
                table.Children.Add(cell);
            }
        }
        blocks.Children.Add(table);
    }

    private TextBlock Text(string value, double size) => new()
    {
        Text = value,
        FontSize = size * zoom,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        LineHeight = size * zoom * 1.65
    };

    private static async Task<SoftwareBitmapSource> CreateImageAsync(byte[] pixels, int width, int height)
    {
        using var rgba = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Rgba8,
            width, height, BitmapAlphaMode.Straight);
        using var bgra = SoftwareBitmap.Convert(rgba, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(bgra);
        return source;
    }

    public void Dispose()
    {
        if (disposed) return;
        Remember();
        disposed = true;
        lifetime.Cancel();
        ClearPage();
        _ = CloseAsync();
    }

    private async Task CloseAsync()
    {
        try
        {
            await reading.CloseAsync();
        }
        finally
        {
            lifetime.Dispose();
        }
    }
}
