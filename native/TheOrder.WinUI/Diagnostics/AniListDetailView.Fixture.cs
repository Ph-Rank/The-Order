using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class AniListDetailView
{
    internal async Task FixtureAsync(string action, string? id)
    {
        if (action.StartsWith("book", StringComparison.Ordinal))
        {
            await publications.FixtureAsync(action, id);
            return;
        }
        if (action == "aniEpisodeFilter")
        {
            episodeList.FilterForFixture(int.TryParse(id, out var filter) ? filter : null);
            return;
        }
        if (action == "aniEpisodeExpand" && int.TryParse(id, out var episode))
        {
            episodeList.ExpandEpisodeForFixture(episode);
            return;
        }
        if (action == "aniEpisodes")
        {
            var idBefore = episodeList.SubjectId;
            var restoreBefore = model.RestoreVersion;
            await episodeList.ExpandAsync();
            if (Active && model.RestoreVersion == restoreBefore && episodeList.SubjectId == idBefore && idBefore is not null)
            {
                scroll.UpdateLayout();
                scroll.ChangeView(null, episodeList.TransformToVisual(body).TransformPoint(new(0, 0)).Y, null, true);
            }
            return;
        }
        switch (action)
        {
            case "aniPreview" when int.TryParse(id, out var value):
                await model.PreviewAsync(value);
                break;
            case "aniConfirm":
                await model.ConfirmAsync();
                break;
            case "aniUserLinks":
                ShowSection(selectionRows.Host);
                break;
            case "aniOpenSaved" when model.UserLinks?.Items.FirstOrDefault(x => x.Target.Id == id) is { } saved:
                await model.OpenUserLinkAsync(saved);
                break;
            case "aniRemoveSaved" when model.UserLinks?.Items.FirstOrDefault(x => x.Target.Id == id) is { } saved:
                await model.RemoveUserLinkAsync(saved.Target);
                break;
            case "aniDecisionCancel":
                AssociationDialog?.Hide();
                break;
            case "aniDecisionConfirm":
                if (AssociationDialog is null)
                    throw new InvalidOperationException("Owned association dialog required.");
                var primary = VisualTree.Find<Button>(AssociationDialog, "PrimaryButton")
                    ?? throw new InvalidOperationException("Native primary button not found.");
                VisualTree.Invoke(primary);
                await Task.Delay(250);
                break;
            case "aniCharacters":
                ShowSection(characters);
                break;
            case "aniStaff":
                ShowSection(staff);
                break;
            case "aniRelations":
                ShowSection(related);
                break;
            case "aniReview":
                ShowSection(matchReview);
                break;
            case "aniContentOriginal":
                languageInfo.IsExpanded = !languageInfo.IsExpanded;
                scroll.UpdateLayout();
                scroll.ChangeView(null, languageInfo.TransformToVisual(body).TransformPoint(new(0, 0)).Y, null, true);
                return;
            case "aniSources":
                ShowSection(sources);
                break;
            case "aniSynopsis":
                synopsis.ExpandForFixture();
                synopsis.StartBringIntoView();
                break;
            case "aniPV":
                availability.ExpandForFixture();
                availability.StartBringIntoView();
                break;
            case "aniPVLoad":
                await availability.StartAsync();
                availability.StartBringIntoView();
                break;
            case "aniPVStart":
                _ = availability.StartAsync();
                break;
            case "aniPVCollapse":
                availability.CollapseForFixture();
                break;
            case "aniPVPlay":
                await availability.PlayForFixtureAsync();
                break;
            case "aniPVProbe":
                await availability.ProbeForFixtureAsync();
                break;
            case "aniPVStop":
                availability.Stop();
                break;
            case "aniChoose":
                await model.ChooseAgainAsync();
                candidateSection.StartBringIntoView();
                break;
            case "watchSources":
                watchLinks.SourcesForFixture();
                break;
            case "watchShow":
                watchLinks.ShowForFixture();
                break;
            case "watchCollapse":
                watchLinks.CollapseForFixture();
                break;
            case "aniExplore" when int.TryParse(id, out var value) &&
                model.Displayed?.Details.Relations.FirstOrDefault(x => x.Media.Id == value) is { } item:
                await model.ExploreAsync(item, scroll.VerticalOffset);
                break;
            case "aniMore":
                await model.MoreAsync();
                break;
        }
    }

    internal override object Report => new { active = Active, state = "AniListMedia", aniList = Evidence };

    private object Evidence => new
    {
        state = model.State.ToString(),
        subjectId = model.Item?.Id,
        mediaId = model.Media?.Id,
        title = title.Text,
        kind = model.Media?.Kind.ToString(),
        historyDepth = model.HistoryDepth,
        canConfirm = model.CanConfirm,
        canAddRelated = model.CanAddRelated,
        relatedSelection = model.RelatedSelection,
        trustedBridge = model.HasTrustedBridge,
        savedLinks = model.UserLinks?.Items.Select(x => new { x.Target, x.State, x.Relation }).ToArray(),
        confirmButtonEnabled = confirm.IsEnabled,
        fromCache = model.Displayed?.FromCache,
        stale = model.Displayed?.IsStale,
        restoredOffset = model.RestoreOffset,
        candidates = model.Match.Candidates.Select(x => x.Id).ToArray(),
        candidateHitTargets = candidates.Children.OfType<Button>().Select(InteractiveCardEvidence.Hit).ToArray(),
        peoplePage = model.PeoplePages.LastOrDefault()?.Details.PeoplePage,
        characters = characterCards.Children.Count,
        characterImages = characterCards.Children.OfType<Border>()
            .Select(x => ((Grid)x.Child).Children.OfType<CoverPresenter>().Select(i => new
            {
                i.SourceStatus,
                i.HasImage,
                i.ActualWidth
            }).FirstOrDefault()).ToArray(),
        staff = model.Staff.Count(),
        staffGroups = staffBody.Children.Count,
        relations = model.Displayed?.Details.Relations.Select(x => new { x.Media.Id, x.Relation }).ToArray(),
        summary = synopsis.Text,
        synopsisVisible = synopsis.Visibility == Visibility.Visible,
        retryVisible = retry.Visibility == Visibility.Visible,
        contentLanguage = languageInfo.Evidence,
        synopsis = synopsis.Evidence,
        status = status.Text,
        playback = availability.Evidence,
        watching = watchLinks.Evidence,
        books = publications.Evidence,
        episodes = episodeList.Inspect(),
        scrollOffset = scroll.VerticalOffset,
        scrollInputVersion = position.InputVersion,
        cover.HasImage,
        cover.SourceStatus,
        width = ActualWidth
    };
}
