using System.Collections.ObjectModel;
using Microsoft.UI.Xaml.Automation;

namespace TheOrder.WinUI.Views;

// An estimated extent under a disc header moves the following discs and the
// scroller's anchor. Measure exact heights and bound the work per batch instead.
internal sealed class MusicDiscTracks : StackPanel
{
    private readonly MusicBrainzDisc disc;
    private readonly Func<MusicBrainzReference, Task>? navigate;
    private readonly ObservableCollection<MusicTrackRow> visible = [];
    private readonly ScrollPageFooter more = new();

    internal ItemsRepeater List { get; } = new()
    {
        Layout = new StableTrackLayout(),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Application.Current.Resources["MusicTrackTemplate"]
    };

    internal MusicDiscTracks(MusicBrainzDisc disc, Func<MusicBrainzReference, Task>? navigate)
    {
        this.disc = disc;
        this.navigate = navigate;
        List.ItemsSource = visible;
        AutomationProperties.SetAutomationId(List, "MusicDiscTracks-" + disc.Position);
        AutomationProperties.SetAutomationId(more, "MusicTrackPageFooter-" + disc.Position);
        Spacing = 8;
        Children.Add(List);
        Children.Add(more);
        more.LoadNext = () =>
        {
            Reveal(visible.Count + 1);
            return Task.CompletedTask;
        };
        Reveal(1);
    }

    internal void Reveal(int position)
    {
        if (position <= visible.Count) return;
        int end = Math.Min(disc.Tracks.Length, Math.Max(visible.Count + 100, position));
        while (visible.Count < end)
            visible.Add(new(disc.Tracks[visible.Count], navigate, disc.Position));
        more.Update(visible.Count < disc.Tracks.Length ? visible.Count : null);
    }
}
