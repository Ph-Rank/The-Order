using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using TheOrder.Presentation;

using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

// One outer scroller, no scrollable character/staff lists inside it. This view
// replaces the existing media body and owns only read-only exploration state.
public sealed partial class AniListDetailView : RelatedMediaPage
{
    private readonly CoverPresenter cover = new()
    {
        Width = 136,
        Height = 190,
        PreserveEntireImage = true,
        ImageCornerRadius = 8,
        VerticalAlignment = VerticalAlignment.Top
    };
    private readonly Grid heading = new() { ColumnSpacing = 20 };
    private readonly TextBlock title = Text(28), alternate = Text(14), type = Text(14), relation = Text(14),
        status = Text(14), selection = Text(13);
    private readonly ContentLanguageInfo languageInfo = new();
    private readonly DetailSynopsis synopsis = new(), bridgeSynopsis = new() { Heading = "" };
    private readonly TagFlowPanel facts = Flow(), actions = Flow(), candidates = Flow(330),
        characterCards = Flow(255), relatedCards = Flow(320), tags = Flow();
    private readonly StackPanel candidateSection, sourceBody = new() { Spacing = 10 };
    private readonly TextBlock relatedNotice = Text(13, "确认对应作品后，可以继续浏览关联作品。");
    private readonly CreditColumnsPanel staffBody = new();
    private readonly SmoothExpander matchReview = Expand("核对条目信息");
    private AniListAssessment? shownReview;
    private readonly Dictionary<string, (bool Main, bool Other, bool OtherOpen)> synopsisStates = new();
    private string? synopsisIdentity;
    private readonly LoadingMark ring = new() { Width = 18, Height = 18 };
    private readonly ScrollPageFooter morePeople = new();
    private readonly Button cancel, refresh, confirm, reject, choose, search, retry, addRelated, savePending;
    private readonly Button toCharacters, toStaff, toRelations, toEpisodes, toTrailer, toWatch;
    private readonly RelatedCover artwork;
    private readonly MediaUserLinkRows selectionRows;
    private readonly TextBox searchText = new()
    {
        PlaceholderText = "原文标题，或 AniList 作品链接",
        MaxLength = 2000,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly SmoothExpander characters = Expand("角色与日语声优"), staff = Expand("制作人员"), genres = Expand("类型与标签"),
        related = Expand("前后作与其他关联"), sources = Expand("资料来源与对应关系");
    private readonly Expander bridgeSummary = Expand("Bangumi 简介");
    private readonly ScrollViewer scroll;
    private readonly DetailPosition position;
    private readonly StackPanel body;
    private readonly AnimeAvailabilityView availability = new();
    private readonly WatchLinksView watchLinks;
    private readonly BookPublicationView publications;
    private readonly BangumiEpisodesView episodeList;
    private readonly AniListDetailsViewModel model;
    private readonly IImagePipeline images;
    private readonly Func<string, Task> openBangumi;
    private long restored;
    private AniListResult[]? shownPages;
    private AniListMatch? shownMatch;
    private readonly Dictionary<string, (TextBlock Names,
        TextBlock NativeNames)> staffRoles = new(StringComparer.Ordinal);

    internal AniListDetailView(RelatedMediaReaders readers, IImagePipeline pipeline, Func<string, Task> bangumi)
    {
        images = pipeline;
        openBangumi = bangumi;
        cover.Pipeline = images;
        watchLinks = new(readers.WatchLinks);
        publications = new(readers);
        episodeList = new(readers.Episodes);
        model = new(readers.Subjects, readers.AniList);
        model.PropertyChanged += StateChanged;

        cancel = Button("取消读取", (_, _) => model.Cancel());
        refresh = Button("刷新资料", async (_, _) => await RefreshAsync());
        retry = Button("重试", async (_, _) => await RefreshAsync(), "AniListRetry");
        confirm = Button("确认使用此条目", ConfirmWork, "AniListConfirm");
        addRelated = Button("添加相关作品", AddRelated, "AniListAddRelated");
        savePending = Button("保存为待核验", async (_, _) => await model.SavePendingAsync(), "AniListSavePending");
        reject = Button("排除此条目", async (_, _) => await model.UnlinkAsync(), "AniListReject");
        ToolTipService.SetToolTip(reject, "取消关联并排除自动匹配；仍可手动核对后重新确认。");
        selectionRows = new(model.OpenUserLinkAsync, model.RemoveUserLinkAsync, model.RestoreAutomaticAsync,
            music: false);
        toCharacters = Jump("\uE77B", "角色与声优", (_, _) => ShowSection(characters), "AniListJumpCharacters");
        toStaff = Jump("\uE716", "制作人员", (_, _) => ShowSection(staff), "AniListJumpStaff");
        toRelations = Jump("\uE8F1", "前后作", (_, _) => ShowSection(related), "AniListJumpRelations");
        toEpisodes = Jump("\uE8FD", "分集目录", async (_, _) => await ShowEpisodesAsync(), "AniListJumpEpisodes");
        toTrailer = Jump("\uE768", "PV", (_, _) =>
        {
            availability.Expand();
            availability.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = InteractionMotion.Enabled,
                VerticalAlignmentRatio = .05
            });
        }, "AniListJumpPV");
        toWatch = Jump("\uE774", "观看渠道", (_, _) => watchLinks.Expand(), "AniListJumpWatch");
        search = Button("查找", async (_, _) => await SearchAsync());
        var searchRow = ResponsiveGrid.CommandRow(searchText, search);
        candidateSection = new() { Spacing = 12, Children = { Text(20, "选择对应作品"), searchRow, candidates } };
        choose = Button("选择其他条目", async (_, _) =>
        {
            await model.ChooseAgainAsync();
            candidateSection.StartBringIntoView();
        });
        AutomationProperties.SetAutomationId(this, "AniListDetail");
        AutomationProperties.SetAutomationId(title, "AniListDetailTitle");
        AutomationProperties.SetAutomationId(selectionRows.Host, "AniListUserSelections");
        AutomationProperties.SetAutomationId(characters, "AniListCharacters");
        AutomationProperties.SetAutomationId(staff, "AniListStaff");
        AutomationProperties.SetAutomationId(related, "AniListRelations");
        AutomationProperties.SetAutomationId(status, "AniListStatus");
        AutomationProperties.SetAutomationId(searchText, "AniListSearch");
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        alternate.Opacity = selection.Opacity = .8;
        heading.DefineColumns(GridLength.Auto, ResponsiveGrid.Star);
        heading.Children.Add(CoverFrame(cover));
        var labels = new StackPanel { Spacing = 9, Children = { type, title, alternate, facts, selection } };
        var overview = MediaHeader(heading, labels, type, relation);
        confirm.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        actions.Children.Add(ring);
        actions.Children.Add(cancel);
        actions.Children.Add(retry);
        actions.Children.Add(confirm);
        actions.Children.Add(addRelated);
        actions.Children.Add(savePending);
        actions.Children.Add(reject);
        actions.Children.Add(choose);
        actions.Children.Add(toCharacters);
        actions.Children.Add(toStaff);
        actions.Children.Add(toRelations);
        artwork = new(cover, "anilist-cover-v1", "bangumi-anilist-fallback", actions, "AniListRetryCover");
        actions.Children.Add(toEpisodes);
        actions.Children.Add(toTrailer);
        actions.Children.Add(toWatch);
        characters.Content = characterCards;
        staff.Content = staffBody;
        genres.Content = tags;
        related.Content = new StackPanel { Spacing = 12, Children = { relatedNotice, relatedCards } };
        sources.Content = new StackPanel { Spacing = 10, Children = { sourceBody, refresh } };
        bridgeSummary.Content = bridgeSynopsis;
        body = new()
        {
            Spacing = 22,
            Children =
            {
                overview, status, actions, matchReview, selectionRows.Host,
                watchLinks, availability, candidateSection,
                synopsis, languageInfo, bridgeSummary, episodeList, publications,
                genres, characters, staff, morePeople, related, sources
            }
        };
        scroll = DetailScroll(body);
        position = new(scroll);
        Children.Add(scroll);
        morePeople.LoadNext = () => model.MoreAsync();
        foreach (var section in new[] { characters, staff })
        {
            section.Expanding += (_, _) => UpdatePeopleFooter();
            section.Collapsed += (_, _) => UpdatePeopleFooter();
        }
        searchText.KeyDown += async (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                await SearchAsync();
            }
        };
        SizeChanged += (_, _) =>
        {
            var narrow = ActualWidth < 520;
            cover.Width = narrow ? 96 : 122;
            cover.Height = narrow ? 136 : 168;
            title.FontSize = narrow ? 23 : 28;
            heading.ColumnSpacing = narrow ? 12 : 24;
        };
    }

    private async void ConfirmWork(object sender, RoutedEventArgs args)
    {
        if (!model.CanConfirm) return;
        var assessment = model.Assessment!;
        if (assessment.RequiresReview)
        {
            var dialog = this.Confirmation("核对差异后关联？",
                string.Join("\n", assessment.Evidence) + "\n\n保存为你的明确选择，个人标题、封面及笔记会保留。", "仍要关联");
            if (!await ConfirmAssociationAsync(dialog)) return;
        }
        if (ReferenceEquals(assessment, model.Assessment) && model.CanConfirm)
            await model.ConfirmAsync();
    }

    private async void AddRelated(object sender, RoutedEventArgs args)
    {
        if (!model.CanAddRelated) return;
        var source = model.Source;
        var target = model.Media;
        var note = new TextBox
        {
            Header = "说明（可选）",
            MaxLength = 1000,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true
        };
        var dialog = this.Confirmation("添加为相关作品？",
            new StackPanel
            {
                Spacing = 12,
                Children = { Text(14, $"《{source?.Title}》 → 《{target?.Title}》\n关系：相关作品。两个条目的身份、简介与出版资料分别保留。"), note }
            },
            "添加相关作品");
        if (await ConfirmAssociationAsync(dialog) && model.Source == source && model.Media == target &&
            model.CanAddRelated)
            await model.AddRelatedAsync(note.Text);
    }

    protected override Task OpenCoreAsync(BangumiRelationItem item, CancellationToken cancellation)
    {
        shownPages = null;
        shownMatch = null;
        candidates.Children.Clear();
        availability.Stop();
        publications.Deactivate();
        watchLinks.Clear();
        artwork.Show();
        searchText.Text = "";
        restored = 0;
        shownReview = null;
        synopsisStates.Clear();
        synopsisIdentity = null;
        synopsis.Expanded = bridgeSynopsis.Expanded = bridgeSummary.IsExpanded = false;
        foreach (var section in new[] { characters, staff, genres, related, sources })
            section.IsExpanded = false;
        return model.OpenAsync(item, cancellation);
    }

    private void StateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Active) Render();
    }

    private void Render()
    {
        var details = model.Displayed?.Details;
        var media = model.Media;
        var bridge = model.OriginalSubject;
        RenderCompanions(details);
        var localizedTitle = RenderHeading(media, bridge);

        var changed = details is null || !ReferenceEquals(shownPages?.FirstOrDefault()?.Details, details);
        if (changed)
        {
            RenderFacts(media, details, bridge, model.IsAnime);
            RenderSources(media);
        }

        RenderMatchReview(media);
        RenderActions(details);
        bool animate = RenderSynopsis(details, localizedTitle);
        var bridgeCover = model.CanUseBangumi ? bridge?.CoverUrl ?? model.Item?.CoverUrl : null;
        artwork.Show(media?.CoverUrl, bridgeCover);

        if (candidateSection.Visibility == Visibility.Visible && !ReferenceEquals(shownMatch, model.Match))
        {
            shownMatch = model.Match;
            RenderCandidates();
        }
        if (!ReferenceEquals(shownPages, model.PeoplePages))
        {
            // Only MoreAsync appends a page. A refresh may return the very same cached first page.
            bool replace = changed || shownPages is null || model.PeoplePages.Length <= shownPages.Length;
            shownPages = model.PeoplePages;
            RenderDetails(details, replace);
            if (replace && details is not null) animate = true;
        }
        if (animate) InteractionMotion.EnterPage(body);
        foreach (var button in relatedCards.Children.OfType<Button>())
            button.IsEnabled = model.CanLoad && model.State == AniListDetailState.Ready;
        relatedNotice.Visibility = VisibilityFor.When(model.HasUnconfirmedPreview);
        UpdatePeopleFooter();
        if (restored != model.RestoreVersion)
        {
            restored = model.RestoreVersion;
            position.Restore(model.RestoreOffset);
        }
    }

    private void RenderCompanions(AniListDetails? details)
    {
        if (model.IsBusy) availability.Stop();
        var linksAllowed = !model.HasUnconfirmedPreview && !model.IsBusy;
        episodeList.SetSource(model.EpisodeSubjectId);
        publications.SetSource(model.OriginalSubject, details, model.CanUseBangumi, linksAllowed);
        watchLinks.Show(model.WatchQuery, details, linksAllowed);
        availability.Show(model.Media?.Id, model.IsAnime, details?.Trailer, model.CanLoad);
    }

    private ContentSelection RenderHeading(AniListMedia? media, BangumiSubjectDetails? bridge)
    {
        cover.FallbackGlyph = model.IsAnime ? "\uE8B2" : "\uE8F1";
        type.Text = media?.TypeName ?? (model.IsAnime ? "动画" : "书籍");
        var localizedTitle = media is not null
            ? ContentLanguage.AniListTitle(media, bridge, model.CanUseBangumi)
            : bridge is not null ? ContentLanguage.BangumiTitle(bridge) : null;
        title.Text = localizedTitle?.Text is { Length: > 0 } chosenTitle
            ? chosenTitle
            : media?.Title ?? bridge?.Title ?? model.Item?.Title ?? "关联作品";
        alternate.Text = string.Join(" / ", (localizedTitle?.Variants.Select(x => x.Text) ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x) && x != title.Text).Distinct());
        alternate.Visibility = VisibilityFor.When(alternate.Text.Length > 0);
        ShowText(selection, model.State == AniListDetailState.Preview ? "预览 · 尚未确认对应作品" : "");
        relation.Text = model.IncomingOrigin is { } previous
            ? $"与《{previous}》的关联 · {Relation(model.IncomingRelation ?? "OTHER")}"
            : $"与《{OriginTitle}》的关联 · {RelationLabel ?? model.Item?.Relation}";
        if (model.RelatedSelection && model.Source is { } relatedSource)
            relation.Text = $"与《{relatedSource.Title}》的关联 · 用户添加的相关作品";
        return localizedTitle ?? ContentLanguage.Select([]);
    }

    private void RenderActions(AniListDetails? details)
    {
        var ready = model.CanLoad;
        var preview = model.State == AniListDetailState.Preview;
        ShowText(status, model.Message);
        ring.IsActive = model.IsBusy;
        ring.Visibility = cancel.Visibility = VisibilityFor.When(ring.IsActive);
        ShowAction(retry, model.State is AniListDetailState.Failed or AniListDetailState.Cancelled, ready);
        ShowAction(confirm, preview, model.CanConfirm);
        confirm.Content = model.CanConfirm && model.Assessment!.Conflict ? "仍要关联此条目" : "确认对应条目";
        ShowAction(addRelated, preview || model.RelatedSelection, model.CanAddRelated);
        addRelated.Style = model.CanConfirm
            ? null
            : (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        ShowAction(savePending, model.PendingReference is not null && details is null, model.CanSavePending);
        selectionRows.Show(model.UserLinks, ready, model.CanRestoreAutomatic, model.IsBridge);
        var canRemove = model.IsBridge && (details is not null || model.SavedUserTargetId is not null);
        ShowAction(reject, canRemove, model.CanUnlink);
        reject.Content = model.RelatedSelection
            ? "移除相关作品"
            : details is null || model.State == AniListDetailState.Ready ? "取消关联" : "排除此条目";
        ShowAction(choose, model.IsBridge && details is not null, ready);

        ShowAction(toCharacters, details is not null, ready);
        ShowAction(toStaff, details is not null, ready);
        ShowAction(toRelations, details is not null, ready);
        toCharacters.Content = model.IsAnime ? "角色与声优" : "角色";
        toStaff.Content = model.IsAnime ? "制作人员" : "作者与制作";
        toRelations.Content = "关联作品";
        ShowAction(toEpisodes, model.EpisodeSubjectId is not null, ready);
        ShowAction(toTrailer, model.IsAnime && details?.Trailer is not null, ready);
        ShowAction(toWatch, model.IsAnime, ready && !model.HasUnconfirmedPreview);
        actions.Visibility = VisibilityFor.When(
            actions.Children.OfType<FrameworkElement>().Any(x => x.Visibility == Visibility.Visible));

        candidateSection.Visibility = VisibilityFor.When(model.IsBridge && details is null && model.Source is not null);
        search.IsEnabled = searchText.IsEnabled = refresh.IsEnabled = ready;
    }

    private bool RenderSynopsis(AniListDetails? details, ContentSelection localizedTitle)
    {
        var preview = model.HasUnconfirmedPreview;
        var media = model.Media;
        var bridge = model.OriginalSubject;
        // Only an established bridge can supply the displayed work's primary synopsis.
        // A mismatched preview keeps the original subject clearly separate.
        var localizedSynopsis = ContentLanguage.Synopsis(details, bridge, model.CanUseBangumi);
        var bridgePrimary = localizedSynopsis.Selected?.Identity.Provider == "Bangumi";
        var synopsisKey = media is not null ? "anilist/" + media.Id + "/" + preview : "bangumi/" + bridge?.Id;
        var previousState = (Main: synopsis.Expanded, Other: bridgeSynopsis.Expanded,
            OtherOpen: bridgeSummary.IsExpanded);
        var synopsisChanged = synopsisIdentity != synopsisKey;
        if (synopsisChanged && synopsisIdentity is not null)
        {
            synopsisStates[synopsisIdentity] = previousState;
            if (synopsisStates.Count > 32) synopsisStates.Remove(synopsisStates.Keys.First());
        }
        var restoredSynopsis = synopsisChanged ? synopsisStates.GetValueOrDefault(synopsisKey) : previousState;
        synopsisIdentity = synopsisKey;
        synopsis.Text = localizedSynopsis.Text.Length > 0 ? localizedSynopsis.Text : "原站暂未提供简介。";
        // A failed/unloaded source is not an authoritative empty synopsis.
        synopsis.Visibility = VisibilityFor.When(details is not null || bridge is not null);
        languageInfo.Show(localizedTitle, localizedSynopsis,
            media is null
                ? ContentLanguage.Select([])
                : ContentLanguage.Aliases(new("AniList", media.Kind.ToString(),
                    media.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)), media.Synonyms));
        synopsis.Heading = "简介";
        bridgeSynopsis.Text = bridgePrimary ? details?.Description ?? "" : bridge?.Summary ?? "";
        bridgeSummary.Header = bridgePrimary ? "其他简介 · AniList 原文" : preview ? "原条目简介 · Bangumi" : "其他简介 · Bangumi";
        bridgeSummary.Visibility = VisibilityFor.When(bridgeSynopsis.Text.Length > 0 &&
            bridgeSynopsis.Text != synopsis.Text);
        synopsis.Expanded = restoredSynopsis.Main;
        bridgeSynopsis.Expanded = restoredSynopsis.Other;
        bridgeSummary.IsExpanded = restoredSynopsis.OtherOpen;
        return synopsisChanged;
    }

    private void RenderMatchReview(AniListMedia? media)
    {
        var source = model.Source;
        var show = model.State == AniListDetailState.Preview && source is not null && media is not null;
        matchReview.Visibility = VisibilityFor.When(show);
        if (!show) return;
        if (model.Assessment is not { } assessment || ReferenceEquals(shownReview, assessment))
            return;
        shownReview = assessment;
        matchReview.Header = assessment.Conflict ? "条目信息有冲突 · 查看差异" : "核对条目信息";
        var comparison = new StackPanel { Spacing = 12 };
        var columns = new CreditColumnsPanel();
        void Add(string provider, string name, string format, string? date)
        {
            var caption = Text(12, provider);
            caption.Opacity = .75;
            var heading = Text(15, name);
            heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var card = new StackPanel
            {
                Spacing = 6,
                Children = { caption, heading, Text(13, format), Text(13, "记录日期 · " + (date ?? "未提供")) }
            };
            columns.Children.Add(CreditCard(card));
        }
        Add("Bangumi · 原条目", source!.Title, source.Platform ?? "未提供形式", source.Date);
        Add("AniList · 候选", media!.Title, Format(media.Format), media.StartDate);
        comparison.Children.Add(columns);
        var raw = new StackPanel { Spacing = 6 };
        foreach (var item in assessment.Evidence) raw.Children.Add(Text(13, item));
        var original = Expand("完整匹配依据");
        original.Content = raw;
        comparison.Children.Add(original);
        matchReview.Content = comparison;
        matchReview.IsExpanded = assessment.Conflict;
    }

    private void RenderCandidates()
    {
        candidates.Children.Clear();
        foreach (var candidate in model.Match.Candidates
            .OrderByDescending(x => model.Source?.ExpectedFormat == x.Format))
        {
            var factsText = string.Join(" · ", new[]
            {
                Format(candidate.Format),
                candidate.StartDate,
                candidate.Episodes is { } count ? count + " 集" : null,
                candidate.Volumes is { } volumes ? volumes + " 卷" : null,
                candidate.Chapters is { } chapters ? chapters + " 话" : null
            }.Where(x => x is not null));
            var body = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    ShellDialog.DialogHeading(candidate.Title),
                    Text(13, candidate.NativeTitle),
                    Text(13, factsText),
                    Text(12, "AniList · " + candidate.Id + " · 查看并关联")
                }
            };
            var assessment = model.Source is { } source ? AniListMatching.Assess(source, candidate) : null;
            if (assessment?.Conflict == true) body.Children.Add(Text(13, "证据有差异，请先核对"));
            if (model.Match.Decisions?.Rejects(MediaIdentityDecisionRules.Target(candidate)) == true)
                body.Children.Add(Text(13, "已排除自动关联 · 可手动核对"));
            var button = Card(body);
            AutomationProperties.SetAutomationId(button, "AniListCandidate-" + candidate.Id);
            button.Click += async (_, _) =>
            {
                if (model.CanLoad)
                {
                    position.Restore(0);
                    await model.PreviewAsync(candidate.Id);
                }
            };
            candidates.Children.Add(button);
        }
    }

    private void UpdatePeopleFooter() =>
        morePeople.Update(characters.IsExpanded || staff.IsExpanded ? model.PeopleCursor : null, model.IsBusy);

    private void RenderDetails(AniListDetails? details, bool replace)
    {
        if (replace)
        {
            characterCards.Children.Clear();
            staffBody.Children.Clear();
            tags.Children.Clear();
            relatedCards.Children.Clear();
            staffRoles.Clear();
        }
        foreach (var section in new[] { characters, staff, genres, related })
            section.Visibility = VisibilityFor.When(details is not null);
        if (details is null) return;

        AppendCharacters(replace);
        RenderStaff(replace);
        if (replace) RenderTagsAndRelations(details);
    }

    private void AppendCharacters(bool replace)
    {
        var allCharacters = model.PeoplePages.SelectMany(x => x.Details.Characters).DistinctBy(x => x.Person.Id)
            .ToArray();
        var anime = model.IsAnime;
        characters.Header = $"{(anime ? "角色与日语声优" : "角色")} · {allCharacters.Length}";
        foreach (var character in allCharacters.Skip(characterCards.Children.Count))
        {
            var image = Picture(character.Person.ImageUrl, 54, 76, "\uE77B");
            var name = ContentLanguage.Person(character.Person, "Character").Text;
            var labels = new StackPanel { Spacing = 5, Children = { Text(15, name), Text(12, Role(character.Role)) } };
            if (character.Person.NativeName.Length > 0 && name != character.Person.NativeName)
                labels.Children.Add(Text(12, character.Person.NativeName));
            if (anime) labels.Children.Add(Text(13, VoiceCaption(character)));
            var frame = CreditCard(Row(image, labels));
            characterCards.Children.Add(frame);
            if (!replace) InteractionMotion.RevealContent(frame, .72f);
        }
    }

    private void RenderStaff(bool replace)
    {
        var anime = model.IsAnime;
        var allStaff = model.Staff.ToArray();
        staff.Header = $"{(anime ? "制作人员" : "作者与制作")} · {allStaff.Length}";
        foreach (var group in allStaff.GroupBy(x => x.Role))
        {
            if (!staffRoles.TryGetValue(group.Key, out var labels))
            {
                var role = Text(12, StaffRole(group.Key));
                role.Opacity = .75;
                labels = (Text(15), Text(12));
                staffRoles.Add(group.Key, labels);
                var card = new StackPanel { Spacing = 6, Children = { role, labels.Names, labels.NativeNames } };
                var frame = CreditCard(card);
                staffBody.Children.Add(frame);
                if (!replace) InteractionMotion.RevealContent(frame, .72f);
            }
            labels.Names.Text = string.Join(" / ", group.Select(x => PersonName(x.Person)));
            labels.NativeNames.Text = string.Join(" / ",
                group.Select(x => x.Person.NativeName).Where(x => x.Length > 0).Distinct());
            labels.NativeNames.Visibility = VisibilityFor
                .When(labels.NativeNames.Text.Length > 0 && labels.NativeNames.Text != labels.Names.Text);
        }
    }

    private void RenderTagsAndRelations(AniListDetails details)
    {
        foreach (var value in details.Genres.Concat(details.Tags).Distinct().Select(ContentLanguage.Term).Distinct())
            tags.Children.Add(new Border
            {
                Background =
                    (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                CornerRadius = new(5),
                Padding = new(8, 4, 8, 4),
                Child = Text(13, value)
            });
        genres.Header = $"类型与标签 · {tags.Children.Count}";
        related.Header = $"关联作品 · {details.Relations.Length}";
        foreach (var item in details.Relations.OrderBy(x => x.Relation is "SEQUEL" or "PREQUEL"
            ? 0
            : x.Relation == "ADAPTATION" ? 1 : 2))
        {
            var kind = item.Media.TypeName + (item.Media.Format.Length == 0 ? " · 发行形式待定" : "");
            var labels = new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    Text(16, ContentLanguage.AniListTitle(item.Media).Text),
                    Text(13, Relation(item.Relation) + " · " + kind)
                }
            };
            var glyph = item.Media.Kind == AniListMediaKind.Anime ? "\uE8B2" : "\uE8F1";
            var button = Card(Row(Picture(item.Media.CoverUrl, 48, 68, glyph), labels));
            AutomationProperties.SetAutomationId(button, "AniListRelation-" + item.Media.Id);
            button.Click += async (_, _) => await model.ExploreAsync(item, scroll.VerticalOffset);
            relatedCards.Children.Add(button);
        }
    }

    private void RenderFacts(AniListMedia? media, AniListDetails? details, BangumiSubjectDetails? bridge, bool isAnime)
    {
        facts.Children.Clear();
        if (media is not null)
        {
            AddFact(Format(media.Format));
            AddFact(Status(media.Status, isAnime));
            if (media.StartDate is { } start) AddFact((isAnime ? "首播 · " : "开始 · ") + start);
            if (media.Episodes is { } eps) AddFact(eps + " 集");
            if (media.Chapters is { } chapters) AddFact(chapters + " 话");
            if (media.Volumes is { } volumes) AddFact(volumes + " 卷");
            if (details?.Studios.Length > 0) AddFact("制作 · " + string.Join(" / ", details.Studios));
        }
        else
        {
            if (bridge?.ReleaseDate is { } date) AddFact(date);
            if (bridge?.Platform is { } platform) AddFact(platform);
        }
    }

    private void RenderSources(AniListMedia? media)
    {
        ExternalLinkButton Link(string name, string url, Func<string, Task> open) =>
            SourceLink(name, url, open, status, "原站暂时无法打开，请稍后重试。");

        sourceBody.Children.Clear();
        sourceBody.Children.Add(Text(14, model.IsBridge ? "作品发现与原始关系 · Bangumi" : "当前作品关系 · AniList"));
        if (media is not null)
        {
            sourceBody.Children.Add(Text(14, "简介、角色与制作资料 · AniList"));
            sourceBody.Children.Add(Link("在 AniList 查看此作品", media.Url, ExternalLinkButton.OpenAniListAsync));
        }
        if (model.Item is { } item)
            sourceBody.Children.Add(Link(model.IsBridge ? "Bangumi 原始条目" : "起始 Bangumi 条目", item.Url, openBangumi));
        if (model.Assessment is { } assessment && model.Source is { } source)
        {
            var raw = new StackPanel { Spacing = 8 };
            foreach (var itemEvidence in assessment.Evidence) raw.Children.Add(Text(13, itemEvidence));
            if (RelationEvidence is { Length: > 0 })
                raw.Children.Add(Text(13, "原始关系 · " + RelationEvidence));
            foreach (var url in source.ExternalLinks) raw.Children.Add(Text(13, "外部编号证据 · " + url));
            sourceBody.Children.Add(new SmoothExpander
            {
                Header = "对应证据",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = raw
            });
        }
    }

    private CoverPresenter Picture(string? url, double width, double height, string glyph) => new()
    {
        FallbackGlyph = glyph,
        Width = width,
        Height = height,
        PreserveEntireImage = true,
        ImageCornerRadius = 5,
        Pipeline = images,
        SourceKey = ImageAddress.Remote(url, "anilist-person-v1"),
        VerticalAlignment = VerticalAlignment.Top
    };

    private static Grid Row(FrameworkElement image, FrameworkElement labels)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.DefineColumns(GridLength.Auto, ResponsiveGrid.Star);
        row.Children.Add(image);
        SetColumn(labels, 1);
        row.Children.Add(labels);
        return row;
    }

    private static Button Card(UIElement child)
    {
        child.IsHitTestVisible = false;
        return new()
        {
            Content = child,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["RelatedCardStyle"]
        };
    }

    private void ShowSection(SmoothExpander section)
    {
        section.ExpandForNavigation();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (Active && section.IsLoaded)
            {
                scroll.UpdateLayout();
                var y = section.TransformToVisual(body).TransformPoint(new(0, 0)).Y;
                scroll.ChangeView(null, y, null, !InteractionMotion.Enabled);
            }
        });
    }

    private Task ShowEpisodesAsync()
    {
        var loading = episodeList.ExpandAsync();
        scroll.UpdateLayout();
        scroll.ChangeView(null, episodeList.TransformToVisual(body).TransformPoint(new(0, 0)).Y,
            null, !InteractionMotion.Enabled);
        // The directory grows below this header. Completion must not scroll back
        // over a subsequent section jump, especially with keyboard/UIA input.
        return loading;
    }

    private void AddFact(string value)
    {
        if (value.Length > 0) facts.Children.Add(Text(13, value));
    }

    private Task SearchAsync() => model.SearchAsync(string.IsNullOrWhiteSpace(searchText.Text)
        ? null
        : searchText.Text.Trim());

    internal override Task RefreshAsync() => model.RefreshAsync();

    internal override void Cancel()
    {
        publications.Cancel();
        model.Cancel();
    }

    internal override bool GoBack() => publications.GoBack() || model.GoBack() == true;

    protected override void OnLeave()
    {
        InteractionMotion.StopPage(body);
        position.Cancel();
        watchLinks.Clear();
        availability.Stop();
        publications.Deactivate();
        episodeList.SetSource(null);
        model.Deactivate();
        artwork.Show();
        ring.IsActive = false;
        characterCards.Children.Clear();
        staffBody.Children.Clear();
        relatedCards.Children.Clear();
        staffRoles.Clear();
        shownPages = null;
        morePeople.Update(null);
    }

    protected override void Release()
    {
        availability.Dispose();
        watchLinks.Dispose();
        publications.Dispose();
        episodeList.Dispose();
        model.PropertyChanged -= StateChanged;
        model.Dispose();
        cover.Pipeline = null;
    }

    private static string PersonName(AniListPerson p) => ContentLanguage.Person(p, "Staff").Text;

    private static string VoiceCaption(AniListCharacter character)
    {
        if (character.VoiceRoles.Length > 0)
            return "日语配音 · " + string.Join(" / ", character.VoiceRoles.Select(VoiceCredit));
        if (character.VoiceActors.Length > 0)
            return "日语配音 · " + string.Join(" / ", character.VoiceActors.Select(PersonName));
        return "暂无声优资料";
    }

    private static string VoiceCredit(AniListVoiceRole voice)
    {
        var name = PersonName(voice.Person);
        if (voice.RoleNotes is { Length: > 0 } note)
        {
            var role = note switch { "Child" => "幼年", "Old" => "老年", _ => note };
            name += $"（{role}）";
        }
        if (voice.DubGroup is { Length: > 0 } group) name += " · " + group;
        return name;
    }

    private static TagFlowPanel Flow(double cardWidth = 0) => new()
    {
        HorizontalSpacing = 12,
        VerticalSpacing = 10,
        MaximumItemWidth = 400,
        CardWidth = cardWidth,
        CenterInlineItems = false
    };

    private static string Format(string value) => value switch
    {
        "TV" => "电视动画",
        "TV_SHORT" => "电视短篇",
        "MOVIE" => "剧场版",
        "OVA" => "OVA",
        "ONA" => "网络动画",
        "SPECIAL" => "特别篇",
        "MUSIC" => "音乐影像",
        "MANGA" => "漫画",
        "NOVEL" => "小说",
        "ONE_SHOT" => "短篇漫画",
        _ => value
    };

    private static string Status(string value, bool anime) => value switch
    {
        "FINISHED" => "已完结",
        "RELEASING" => anime ? "播出中" : "连载中",
        "NOT_YET_RELEASED" => anime ? "尚未播出" : "尚未发行",
        "CANCELLED" => "已取消",
        "HIATUS" => "暂停",
        _ => value
    };

    private static string Role(string value) => value switch
    {
        "MAIN" => "主要角色",
        "SUPPORTING" => "配角",
        "BACKGROUND" => "背景角色",
        _ => value
    };

    private static string StaffRole(string value) => value switch
    {
        "Director" => "导演",
        "Series Composition" => "系列构成",
        "Original Creator" => "原作",
        "Story" => "故事",
        "Art" => "作画",
        "Story & Art" => "故事与作画",
        "Illustration" => "插画",
        "Music" => "音乐",
        "Character Design" => "角色设计",
        "Animation Director" => "作画监督",
        "Sound Director" => "音响监督",
        "Script" => "脚本",
        _ => value
    };

    private static string Relation(string value) => value switch
    {
        "SEQUEL" => "续作",
        "PREQUEL" => "前作",
        "ADAPTATION" => "改编关联",
        "SOURCE" => "原作",
        "SIDE_STORY" => "外传",
        "SPIN_OFF" => "衍生",
        "ALTERNATIVE" => "不同版本 / 演绎",
        "SUMMARY" => "总集篇",
        "PARENT" => "本篇",
        "CHARACTER" => "角色关联",
        "COMPILATION" => "合集",
        "CONTAINS" => "收录",
        _ => "其他关联"
    };
}
