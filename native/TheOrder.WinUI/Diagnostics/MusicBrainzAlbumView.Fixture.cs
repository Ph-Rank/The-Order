using Microsoft.UI.Xaml.Automation;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class MusicBrainzAlbumView
{
    private Task EntityForFixture(MusicBrainzReference reference) => EntityActive
        ? entityView?.FollowForFixture(reference) ?? Task.CompletedTask : OpenEntityAsync(reference);

    internal Task FixtureAsync(string action, string? id)
    {
        switch (action)
        {
            case "musicOriginal":
                languageInfo.IsExpanded = true;
                languageInfo.StartBringIntoView();
                break;
            case "musicPreview" when id is not null: return model.PreviewAsync(id);
            case "musicConfirm": return model.ConfirmAsync();
            case "musicEditions": return model.ChooseEditionAsync();
            case "musicTrack" when int.TryParse(id, out var position) && position is > 0 and <= 1000:
                TrackForFixture(position);
                break;
            case "musicEntity" when MusicBrainzReference.TryParse(id, out var reference) && reference is not null:
                return EntityForFixture(reference);
            case "musicEntityBack":
                GoBack();
                break;
            case "musicTracks":
                TracksForFixture(int.TryParse(id, out var n) ? n : null);
                break;
        }
        return Task.CompletedTask;
    }

    internal void TracksForFixture(int? position)
    {
        var target = discs.Children.OfType<Expander>()
            .FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == "MusicDisc-" + (position ?? 1));
        if (target is null) return;
        target.IsExpanded = true;
        scroll.UpdateLayout();
        scroll.ChangeView(null, target.TransformToVisual((UIElement)scroll.Content).TransformPoint(new(0, 0)).Y,
            null, true);
    }

    private MusicTrackRowView? fixtureTrack;

    private static ItemsRepeater? TrackRepeater(Expander disc) => (disc.Content as MusicDiscTracks)?.List;

    internal void TrackForFixture(int position)
    {
        TracksForFixture(1);
        scroll.UpdateLayout();
        var disc = discs.Children.OfType<Expander>().FirstOrDefault();
        if (disc?.Content is not MusicDiscTracks tracks) return;
        tracks.Reveal(position);
        scroll.UpdateLayout();
        var element = tracks.List.TryGetElement(position - 1);
        if (element is Border { Child: MusicTrackRowView track })
        {
            fixtureTrack = track;
            track.ExpandForFixture();
            track.StartBringIntoView();
        }
    }

    internal override object Report => new
    {
        active = Active,
        state = "MusicAlbum",
        subjectId = model.Item?.Id,
        kind = "Music",
        title = model.Item?.Title,
        rawRelation = model.Item?.Relation,
        RelationLabel,
        RelationEvidence,
        originTitle = OriginTitle,
        sourceUrl = model.Item?.Url,
        music = Evidence
    };

    internal object Evidence => new
    {
        contentLanguage = languageInfo.Evidence,
        originalTitle = originalTitle.Text,
        state = model.State.ToString(),
        subjectId = model.Item?.Id,
        title = title.Text,
        status = status.Text,
        model.SelectionReason,
        listening = listening.Evidence,
        artistCredits = model.Displayed?.Album.Release.ArtistCredits,
        artistLinks = (artistLinks.Content as TagFlowPanel)?.Children.OfType<HyperlinkButton>()
            .Select(InteractiveCardEvidence.Hit).ToArray(),
        releaseId = model.Displayed?.Album.Release.Id,
        releaseGroupId = model.Displayed?.Album.Release.ReleaseGroupId,
        date = model.Displayed?.Album.Release.Date,
        labels = model.Displayed?.Album.Release.Labels,
        discs = model.Displayed?.Album.Discs.Select(x => new
        {
            x.Position,
            x.Title,
            x.Format,
            tracks = x.Tracks.Length,
            recordings = x.Tracks.Count(t => t.RecordingId is not null),
            works = x.Tracks.Sum(t => t.Works.Length),
            personnel = x.Tracks.Sum(t => t.Credits.Length)
        }).ToArray(),
        fromCache = model.Displayed?.FromCache,
        stale = model.Displayed?.IsStale,
        trackDetail = fixtureTrack?.Evidence,
        trackRows = discs.Children.OfType<Expander>().Select(TrackRepeater).OfType<ItemsRepeater>()
            .SelectMany(x => Enumerable.Range(0, Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(x))
                .Select(n => (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(x, n) as Border)?.Child)
                .OfType<MusicTrackRowView>())
            .Select(x => x.Evidence).ToArray(),
        candidateIds = model.Match?.Search.Candidates.Select(x => x.Id).ToArray(),
        canConfirm = model.CanConfirm,
        cover.SourceStatus,
        cover.HasImage,
        coverUrl = model.Displayed?.Album.CoverUrl,
        width = ActualWidth,
        titleWidth = title.ActualWidth,
        scrollOffset = scroll.VerticalOffset,
        visibleDiscs = discs.Children.OfType<Expander>().Where(x => x.IsExpanded)
            .Select(x => AutomationProperties.GetAutomationId(x)).ToArray(),
        entityActive = EntityActive,
        entity = EntityActive ? entityView?.Evidence : null,
        coverFallback = artwork.UsingBackup,
        trackScrollers = VisualTree.Descendants(tracksSection).OfType<ScrollViewer>().Count(),
        realizedTracks = discs.Children.OfType<Expander>().Select(TrackRepeater).OfType<ItemsRepeater>()
            .Select(x => new
            {
                count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(x),
                rowHeights = Enumerable.Range(0,
                    Math.Min(5, Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(x)))
                    .Select(n => (Microsoft.UI.Xaml.Media.VisualTreeHelper
                    .GetChild(x, n) as FrameworkElement)?.ActualHeight).ToArray()
            }).ToArray()
    };
}
