using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

[Microsoft.UI.Xaml.Data.Bindable]
public sealed class MusicTrackRow(MusicBrainzTrack track, Func<MusicBrainzReference, Task>? navigate = null,
    int discPosition = 1)
{
    public MusicBrainzTrack Track => track;
    public int DiscPosition => discPosition;
    public Func<MusicBrainzReference, Task>? Navigate => navigate;
    public bool IsExpanded { get; set; }
    public bool HasDetails => track.Works.Length > 0 || track.ArtistCredits.Length > 0 ||
        track.Credits.Length > 0 || track.RecordingId is not null;

    public string Duration => track.LengthMs is { } duration
        ? TimeSpan.FromMilliseconds(duration).ToString(duration >= 3600000
            ? @"h\:mm\:ss"
            : @"m\:ss", CultureInfo.InvariantCulture)
        : "";
}

// The row expands in its parent's viewport. It never introduces another ScrollViewer.
public sealed class MusicTrackRowView : StackPanel
{
    private StackPanel? detailBody;
    private bool compact;
    public static readonly DependencyProperty RowProperty = DependencyProperty
        .Register(nameof(Row), typeof(MusicTrackRow), typeof(MusicTrackRowView),
        new PropertyMetadata(null, (sender, _) => ((MusicTrackRowView)sender).Render()));

    public MusicTrackRow? Row
    {
        get => GetValue(RowProperty) as MusicTrackRow;
        set => SetValue(RowProperty, value);
    }

    public MusicTrackRowView() { HorizontalAlignment = HorizontalAlignment.Stretch; }

    internal void ExpandForFixture()
    {
        if (Row is { } row)
        {
            row.IsExpanded = true;
            Render();
        }
    }

    internal object Evidence => new
    {
        position = Row?.Track.Position,
        expanded = Row?.IsExpanded,
        recording = Row?.Track.RecordingId,
        works = Row?.Track.Works.Select(x => new { x.Id, x.Title }).ToArray(),
        compact,
        width = ActualWidth,
        detailWidth = detailBody?.ActualWidth,
        links = VisualTree.Descendants(this).OfType<HyperlinkButton>().Select(InteractiveCardEvidence.Hit).ToArray()
    };

    private void Render()
    {
        Children.Clear();
        detailBody = null;
        if (Row is not { } row) return;
        var grid = TrackHeading(row);
        Children.Add(grid);
        if (!row.HasDetails) return;

        // Preserve the exact collapsed height. Materialize credits and work links
        // on first expansion, reusing them on later toggles of this row.
        var details = new StackPanel
        {
            Spacing = 12,
            MaxWidth = 780,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new(38, 8, 0, 8),
            Padding = new(16, 12, 16, 12),
            CornerRadius = new(8),
            Background = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["SubtleFillColorSecondaryBrush"]
        };
        detailBody = details;
        var disclosure = new DisclosureBody { IsExpanded = row.IsExpanded, Children = { details } };
        if (row.IsExpanded) PopulateDetails(row, details);
        var toggle = new MediaRowButton("详情");
        toggle.ShowExpanded(row.IsExpanded);
        AutomationProperties.SetName(toggle, row.Track.Title + " · 制作与来源");
        AutomationProperties.SetAutomationId(toggle, $"MusicTrackDetails-{row.DiscPosition}-{row.Track.Position}");
        toggle.Click += (_, _) =>
        {
            if (details.Children.Count == 0) PopulateDetails(row, details);
            disclosure.IsExpanded = row.IsExpanded = !row.IsExpanded;
            toggle.ShowExpanded(row.IsExpanded);
        };
        Grid.SetColumn(toggle, 4);
        grid.Children.Add(toggle);
        Children.Add(disclosure);
    }

    private Grid TrackHeading(MusicTrackRow row)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.DefineColumns(new(28), ResponsiveGrid.Star, new(.38, GridUnitType.Star), new(48), new(66));
        grid.DefineRows(GridLength.Auto, GridLength.Auto);
        var number = Text(13, row.Track.Number);
        number.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MetadataTextStyle"];
        number.Margin = new(0, 5, 0, 0);
        grid.Children.Add(number);
        var name = Text(15, row.Track.Title);
        name.FontWeight = FontWeights.SemiBold;
        name.LineHeight = 23;
        name.Margin = new(0, 4, 0, 0);
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);
        var artist = Text(13, row.Track.Artist);
        artist.Opacity = .72;
        artist.Visibility = VisibilityFor.When(row.Track.Artist.Length > 0);
        Grid.SetColumn(artist, 2);
        grid.Children.Add(artist);
        var duration = Text(13, row.Duration);
        duration.HorizontalAlignment = HorizontalAlignment.Right;
        duration.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SecondaryTextStyle"];
        duration.Margin = new(0, 5, 0, 0);
        Grid.SetColumn(duration, 3);
        grid.Children.Add(duration);
        bool? previousCompact = null;
        void Reflow()
        {
            var next = grid.ActualWidth < 620;
            if (previousCompact == next) return;
            previousCompact = compact = next;
            grid.ColumnDefinitions[2].Width = next || row.Track.Artist.Length == 0 ? new(0) : new(.38, GridUnitType.Star);
            Grid.SetColumn(artist, next ? 1 : 2);
            Grid.SetRow(artist, next ? 1 : 0);
            artist.Margin = next ? new(0, 4, 0, 0) : new(0, 5, 0, 0);
            Grid.SetColumnSpan(name, next ? 2 : 1);
        }
        grid.SizeChanged += (_, _) => Reflow();
        Reflow();
        return grid;
    }

    private static void PopulateDetails(MusicTrackRow row, StackPanel details)
    {
        var track = row.Track;
        var recordingBody = new StackPanel { Spacing = 8 };
        if (track.ArtistCredits.Length > 0)
            recordingBody.Children
                .Add(Labeled("曲目署名", MusicDetailFormatting.Artists(track.ArtistCredits, row.Navigate)));
        // Credits retains the previous cache contract; linked Work credits appear once under their Work.
        var recordingCredits = track.Credits;
        if (track.Works.Length > 0 && recordingCredits.Length > 0)
        {
            var workCredits = track.Works.SelectMany(x => x.Credits).ToHashSet();
            recordingCredits = [.. recordingCredits.Where(x => !workCredits.Contains(x))];
        }
        if (recordingCredits.Length > 0)
            recordingBody.Children
                .Add(MusicDetailFormatting.Credits(recordingCredits, row.Navigate));
        if (track.RecordingId is { } recording)
            recordingBody.Children.Add(Link("录音资料 →", new(MusicBrainzEntityKind.Recording, recording),
                row.Navigate, $"MusicTrackRecording-{row.DiscPosition}-{track.Position}"));
        if (recordingBody.Children.Count > 0) details.Children.Add(recordingBody);
        foreach (var work in track.Works)
        {
            var workBody = new StackPanel { Spacing = 8 };
            workBody.Children.Add(Labeled("音乐作品", Link(work.Title + " →", new(MusicBrainzEntityKind.Work, work.Id),
                row.Navigate, $"MusicTrackWork-{row.DiscPosition}-{track.Position}-{work.Id}")));
            var type = MusicDetailFormatting.WorkType(work.Type);
            var languages = string.Join(" / ", work.Languages.Select(MusicDetailFormatting.Language));
            var facts = string.Join(" · ", new[] { type, languages }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (facts.Length > 0)
            {
                var fact = Text(12, facts);
                fact.Opacity = .7;
                fact.Margin = new(92, 0, 0, 0);
                workBody.Children.Add(fact);
            }
            if (work.Credits.Length > 0)
                workBody.Children
                    .Add(MusicDetailFormatting.Credits(work.Credits, row.Navigate));
            details.Children.Add(new Border
            {
                BorderBrush =
                    (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["DividerBrush"],
                BorderThickness = new(2, 0, 0, 0),
                Padding = new(14, 4, 0, 4),
                Child = workBody
            });
        }
    }

    private static Grid Labeled(string caption, FrameworkElement value)
    {
        var result = new Grid { ColumnSpacing = 14 };
        result.DefineColumns(new(78), ResponsiveGrid.Star);
        var label = Text(13, caption);
        label.Opacity = .65;
        label.Margin = new(0, 7, 0, 0);
        result.Children.Add(label);
        Grid.SetColumn(value, 1);
        result.Children.Add(value);
        return result;
    }

    private static HyperlinkButton Link(string label, MusicBrainzReference reference,
        Func<MusicBrainzReference, Task>? navigate, string automationId)
    {
        var caption = new TextBlock { Text = label, FontSize = 13, TextWrapping = TextWrapping.Wrap };
        var link = MusicDetailFormatting.EntityLink(caption, reference, navigate);
        AutomationProperties.SetAutomationId(link, automationId);
        return link;
    }
}
