using Microsoft.UI.Xaml.Media;

namespace TheOrder.WinUI.Views;

public sealed partial class WalkthroughReaderView
{
    private object? endEvidence;

    internal void SetGraphForFixture(bool value)
    {
        modes.SelectedItem = value ? graphTab : bodyTab;
        RenderRoute();
    }

    internal void SetOriginalForFixture(bool value)
    {
        original.IsOn = value;
        RenderRoute();
    }

    internal void InvokeRouteForFixture(string key)
    {
        var document = model.Document ?? throw new InvalidOperationException();
        int index = SelectedFirstComboBox.FindOption(document.Segments, s => s.Key == key);
        if (index < 0) throw new InvalidDataException();
        OpenStep(index, 0);
    }

    internal object LayoutForFixture()
    {
        var buttons = VisualTree.Descendants(overview).OfType<Button>().ToArray();
        return new
        {
            width = ActualWidth,
            guides = model.Items.Length,
            selected = model.Document?.Summary.Id,
            routes = model.Document?.Segments.Length,
            steps = model.Document?.Segments.Sum(s => s.Steps.Length),
            sectionKeys = model.Document?.Sections.Select(s => s.Key),
            graph = ShowGraph,
            routeIndex = routes.OptionIndex,
            graphNodes = buttons.Length,
            cards = steps.Children.Count,
            primaryFont = 16,
            originalVisible = original.IsOn,
            dateHeadings = model.Document?.Segments.ElementAtOrDefault(routes.OptionIndex)?.Steps
                .Count(GuideReadingText.IsHeading) ?? 0,
            status = status.Text,
            bodyWidth = body.ActualWidth,
            mapWidth = overview.ActualWidth,
            overviewSelectableText = buttons.Any(button => VisualTree.Descendants(button).OfType<TextBlock>()
                .Any(text => text.IsTextSelectionEnabled)),
            listWidth = guides.ActualWidth,
            bodyOffset = stepScroll.VerticalOffset,
            flow = flow.Evidence,
            end = endEvidence,
            modeControl = "SelectorBar",
            overflow = body.ActualWidth > ActualWidth + 1 || guides.ActualWidth > ActualWidth + 1
        };
    }

    internal Task ProbeGraphForFixtureAsync(string? action = null, string? id = null) =>
        flow.ProbeForFixtureAsync(action, id);

    internal Task CaptureGraphForFixtureAsync(string path) => flow.CaptureForFixtureAsync(path);

    internal async Task EndForFixtureAsync()
    {
        if (shownDocument is not { } document || routes.OptionIndex < 0)
            throw new InvalidOperationException();
        SetGraphForFixture(false);
        shownSteps = document.Segments[routes.OptionIndex].Steps.Length;
        RenderRoute();
        UpdateLayout();
        await Task.Delay(120);
        stepScroll.ChangeView(null, stepScroll.ScrollableHeight, null, true);
        await Task.Delay(120);
        UpdateLayout();
        var last = steps.Children.OfType<Border>().LastOrDefault() ?? throw new InvalidOperationException();
        var clips = new List<object>();
        bool visible = true;
        for (DependencyObject? parent = last; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ScrollViewer scroll && scroll.ActualHeight > 0)
            {
                var top = last.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point());
                bool fits = top.Y >= -1 && top.Y + last.ActualHeight <= scroll.ViewportHeight + 1;
                visible &= fits;
                clips.Add(new
                {
                    scroll.Name,
                    top = top.Y,
                    bottom = top.Y + last.ActualHeight,
                    viewport = scroll.ViewportHeight,
                    fits
                });
            }
        endEvidence = new
        {
            visible,
            offset = stepScroll.VerticalOffset,
            maximum = stepScroll.ScrollableHeight,
            lastIndex = document.Segments[routes.OptionIndex].Steps.Length - 1,
            clips
        };
    }
}
