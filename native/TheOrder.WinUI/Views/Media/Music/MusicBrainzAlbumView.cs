using System.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using TheOrder.Presentation;

using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

// Reuses the readonly media host and shell back path. This page is instantiated once per host;
// no music requests happen until a Bangumi music card is opened.
public sealed partial class MusicBrainzAlbumView : RelatedMediaPage
{
    private readonly TextBlock title = Text(28), type = Text(14), artist = Text(16);
    private readonly TextBlock originalTitle = Text(14), releaseLine = Text(14);
    private readonly ContentControl artistLinks = new()
    {
        Visibility = Visibility.Collapsed,
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock relation = Text(14), status = Text(14), choiceReason = Text(13);
    private readonly ContentLanguageInfo languageInfo = new();
    private readonly DetailSynopsis summary = new() { Heading = "简介 · Bangumi" };
    private readonly MusicListeningView listening;
    private readonly TagFlowPanel releaseFacts = MusicDetailFormatting.Facts();
    private readonly TextBlock coverCredit = Text(14);
    private readonly CoverPresenter cover = new()
    {
        FallbackGlyph = "\uE8D6",
        Width = 136,
        Height = 136,
        PreserveEntireImage = true,
        ImageCornerRadius = 8
    };
    private readonly Grid header = new() { ColumnSpacing = 20 };
    private readonly LoadingMark ring = new() { Width = 18, Height = 18 };
    private readonly Button cancel, retry, editions, refresh, confirm, reject, showTracks, search;
    private readonly Button addRelated, savePending;
    private readonly TextBox searchQuery = new()
    {
        PlaceholderText = "专辑名，或 MusicBrainz 发行版 / 专辑组链接",
        MaxLength = 2000,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly RelatedCover artwork;
    private readonly MediaUserLinkRows selectionRows;
    private readonly CreditColumnsPanel candidates = new();
    private readonly StackPanel discs = new() { Spacing = 12 }, personnel = new() { Spacing = 8 };
    private readonly StackPanel candidateSection, tracksSection;
    private readonly TagFlowPanel actions, confirmActions;
    private readonly Expander credits = Expand("制作人员"), sources = Expand("资料来源"), raw = Expand("关系说明与匹配依据");
    private readonly StackPanel sourceBody = new() { Spacing = 8 }, rawBody = new() { Spacing = 8 };
    private readonly ScrollViewer scroll;
    private readonly DetailPosition position;
    private readonly MusicAlbumViewModel model;
    private readonly Func<string, Task> bangumiLink;
    private MusicBrainzAlbum? shownAlbum;
    private MusicBrainzMatchResult? shownMatch;
    private readonly MusicBrainzEntityDetailView? entityView;

    private bool EntityActive => entityView?.Visibility == Visibility.Visible;
    private double entityReturnOffset;

    internal MusicBrainzAlbumView(IBangumiSubjectDetailsReader subjects, IMusicBrainzReader music,
        IImagePipeline images, Func<string, Task> openBangumi,
        IMusicBrainzEntityReader? entities = null)
    {
        cover.Pipeline = images;
        bangumiLink = openBangumi;
        model = new(subjects, music);
        model.PropertyChanged += StateChanged;
        listening = new(music as IMusicListeningReader);
        selectionRows = new(model.OpenUserLinkAsync, model.RemoveUserLinkAsync, model.RestoreAutomaticAsync,
            music: true);
        AutomationProperties.SetAutomationId(this, "MusicAlbumDetail");
        AutomationProperties.SetAutomationId(title, "MusicAlbumTitle");
        AutomationProperties.SetAutomationId(status, "MusicAlbumStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        tracksSection = new() { Spacing = 12, Children = { Text(22, "曲目列表"), discs } };
        cancel = Button("取消读取", (_, _) => model.Cancel(), "MusicAlbumCancel");
        retry = Button("重试", async (_, _) => await RefreshAsync(), "MusicAlbumRetry");
        editions = Button("切换发行版", async (_, _) => await model.ChooseEditionAsync(), "MusicAlbumEditions");
        showTracks = Jump("\uE8FD", "曲目列表", (_, _) => tracksSection.StartBringIntoView(), "MusicAlbumShowTracks");
        search = Button("查找专辑", async (_, _) => await SearchAsync(), "MusicAlbumSearch");
        refresh = Button("刷新音乐资料", async (_, _) => await RefreshAsync());
        confirm = Button("确认使用此发行版", ConfirmEdition, "MusicAlbumConfirm");
        addRelated = Button("添加相关发行版", async (_, _) => await model.AddRelatedAsync(), "MusicAlbumAddRelated");
        savePending = Button("保存为待核验", async (_, _) => await model.SavePendingAsync(), "MusicAlbumSavePending");
        reject = Button("排除此发行版", async (_, _) => await model.UnlinkAsync(), "MusicAlbumReject");
        ToolTipService.SetToolTip(reject, "取消关联并排除自动匹配；仍可手动核对后重新确认。");
        AutomationProperties.SetAutomationId(searchQuery, "MusicAlbumSearchQuery");
        AutomationProperties.SetAutomationId(tracksSection, "MusicAlbumTracks");
        AutomationProperties.SetAutomationId(sources, "MusicAlbumSources");
        title.FontWeight = FontWeights.SemiBold;
        choiceReason.Opacity = .8;
        credits.Visibility = Visibility.Collapsed;
        confirm.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        cover.ImageCornerRadius = 7;
        var coverFrame = CoverFrame(cover);
        header.DefineColumns(GridLength.Auto, ResponsiveGrid.Star);
        header.Children.Add(coverFrame);
        originalTitle.Opacity = .7;
        releaseLine.Opacity = .8;
        releaseFacts.HorizontalSpacing = 18;
        releaseFacts.VerticalSpacing = 6;
        releaseFacts.MaximumItemWidth = 340;
        var info = new StackPanel
        {
            Spacing = 6,
            Children = { type, title, originalTitle, artist, artistLinks, releaseLine, releaseFacts, choiceReason }
        };
        var albumHeader = MediaHeader(header, info, type, relation);
        actions = new()
        {
            HorizontalSpacing = 8,
            VerticalSpacing = 8,
            Children = { ring, cancel, retry, showTracks, editions, savePending }
        };
        var chooseAgain = Button("重新选择", (_, _) => model.BackToEditions());
        confirmActions = new()
        {
            HorizontalSpacing = 8,
            VerticalSpacing = 8,
            Children = { confirm, addRelated, chooseAgain }
        };
        artwork = new(cover, "musicbrainz-album-v1", "bangumi-music-fallback", actions,
            "MusicAlbumRetryCover", () => coverCredit.Text = "封面 · 沿用 Bangumi");
        var searchRow = ResponsiveGrid.CommandRow(searchQuery, search);
        candidateSection = new() { Spacing = 12, Children = { Text(22, "选择发行版"), searchRow, candidates } };
        credits.Content = personnel;
        raw.Content = rawBody;
        raw.Expanding += (_, _) => RenderEvidence();
        sources.Content = new StackPanel
        {
            Spacing = 8,
            Children = { sourceBody, raw, refresh, selectionRows.Restore, reject }
        };
        var overview = new StackPanel
        {
            Spacing = 12,
            Children = { albumHeader, status, actions, confirmActions, selectionRows.Host, candidateSection }
        };
        var body = new StackPanel
        {
            Spacing = 20,
            MaxWidth = 1160,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { overview, listening, tracksSection, credits, summary, languageInfo, sources }
        };
        scroll = DetailScroll(body);
        position = new(scroll);
        Children.Add(scroll);
        searchQuery.KeyDown += async (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter && model.CanLoad)
            {
                e.Handled = true;
                await SearchAsync();
            }
        };
        SizeChanged += (_, _) =>
        {
            var narrow = ActualWidth < 600;
            cover.Width = cover.Height = narrow ? 96 : 136;
            title.FontSize = narrow ? 22 : 26;
            header.ColumnSpacing = narrow ? 14 : 24;
        };
        if (entities is not null)
        {
            entityView = new(entities, music as IMusicListeningReader, ReturnFromEntity)
            {
                Visibility = Visibility.Collapsed
            };
            Children.Add(entityView);
        }
    }

    private async void ConfirmEdition(object sender, RoutedEventArgs args)
    {
        if (!model.CanConfirm) return;
        var review = model.Assessment!;
        if (review.HasConflict)
        {
            var dialog = this.Confirmation("仍要使用这个发行版？", "日期、目录编号或其他发行资料存在差异。请核对版本和曲目；原有个人资料会保留。", "仍要关联");
            if (!await ConfirmAssociationAsync(dialog)) return;
        }
        if (ReferenceEquals(model.Assessment, review) && model.CanConfirm)
            await model.ConfirmAsync();
    }

    protected override Task OpenCoreAsync(BangumiRelationItem item, CancellationToken cancellation)
    {
        entityView?.Deactivate();
        if (entityView is not null) entityView.Visibility = Visibility.Collapsed;
        scroll.Visibility = Visibility.Visible;
        position.Restore(0);
        shownMatch = null;
        sources.IsExpanded = raw.IsExpanded = credits.IsExpanded = false;
        candidates.Children.Clear();
        artwork.Show();
        searchQuery.Text = "";
        return model.OpenAsync(item, cancellation);
    }

    private void StateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Active) Render();
    }

    private void Render()
    {
        var album = model.Displayed?.Album;
        var source = model.RelatedSelection ? null : model.SourceDetails?.Details;
        var item = model.Item;
        listening.SetContext(album is null ? null : new(MusicBrainzEntityKind.Release, album.Release.Id));
        var localizedTitle = RenderHeading(album, source, item);
        RenderActions(album, source);

        if (model.State == MusicAlbumState.LoadingSource) shownMatch = null;
        if (candidateSection.Visibility == Visibility.Visible && !ReferenceEquals(shownMatch, model.Match))
        {
            shownMatch = model.Match;
            RenderCandidates();
        }
        tracksSection.Visibility = VisibilityFor.When(album?.Discs.Length > 0);
        bool changed = !ReferenceEquals(shownAlbum, album);
        if (changed || album is null)
        {
            RenderReleaseFacts(album, source);
            RenderSources(album, item);
        }
        if (raw.IsExpanded) RenderEvidence();
        if (changed)
        {
            shownAlbum = album;
            var artists = album?.Release.ArtistCredits;
            artistLinks.Content = artists is { Length: > 0 }
                ? MusicDetailFormatting.Artists(artists.Value, entityView is not null ? OpenEntityAsync : null) : null;
            artistLinks.Visibility = VisibilityFor.When(artistLinks.Content is not null);
            RenderDiscs(album);
            if (album is not null) InteractionMotion.EnterPage(scroll);
        }
        var localizedSummary = ContentLanguage.Synopsis(null, source, true);
        languageInfo.Show(localizedTitle, localizedSummary);
        summary.Text = localizedSummary.Text;
        summary.Visibility = VisibilityFor.When(summary.Text.Length > 0);
        var bridgeCover = model.RelatedSelection || model.State == MusicAlbumState.Preview
            ? null
            : source?.CoverUrl ?? item?.CoverUrl;
        artwork.Show(album?.CoverUrl, bridgeCover);
        coverCredit.Text = album?.CoverUrl is not null && !artwork.UsingBackup
            ? "封面 · Cover Art Archive"
            : "封面 · 沿用 Bangumi";
        actions.Visibility = VisibilityFor
            .When(actions.Children.OfType<FrameworkElement>().Any(x => x.Visibility == Visibility.Visible));
    }

    private ContentSelection RenderHeading(MusicBrainzAlbum? album, BangumiSubjectDetails? source,
        BangumiRelationItem? item)
    {
        var localizedTitle = album is not null
            ? ContentLanguage.MusicTitle(album, source, model.State == MusicAlbumState.Ready)
            : source is not null ? ContentLanguage.BangumiTitle(source) : null;
        title.Text = localizedTitle?.Text is { Length: > 0 } selectedTitle
            ? selectedTitle
            : album?.Release.Title ?? source?.Title ?? item?.Title ?? "音乐";
        originalTitle.Text = localizedTitle?.OriginalText ?? "";
        originalTitle.Visibility = VisibilityFor.When(originalTitle.Text.Length > 0 &&
            originalTitle.Text != title.Text);
        type.Text = album?.GroupType switch { "Album" => "专辑", "Single" => "单曲", "EP" => "EP", _ => "音乐" };
        artist.Text = album?.Release.Artist switch
        {
            "Various Artists" => "Various Artists（合辑）",
            { Length: > 0 } performer => performer,
            _ => string.Join(" / ", source?.MusicFacts?.Artists ?? [])
        };
        choiceReason.Text = model.SelectionReason;
        choiceReason.Visibility = VisibilityFor.When(model.State == MusicAlbumState.Preview);
        artist.Visibility = VisibilityFor.When(artist.Text.Length > 0 &&
            album?.Release.ArtistCredits.Length is not > 0);
        var relationLabel = RelationLabel ?? item?.Relation ?? "";
        relation.Text = OriginTitle.Length == 0 ? relationLabel : $"与《{OriginTitle}》的关联 · {relationLabel}";
        if (model.RelatedSelection) relation.Text = $"与《{model.Source?.Title}》的关联 · 用户添加的相关发行版";
        return localizedTitle ?? ContentLanguage.Select([]);
    }

    private void RenderActions(MusicBrainzAlbum? album, BangumiSubjectDetails? source)
    {
        ShowText(status, model.Message);
        ring.IsActive = model.IsBusy;
        ring.Visibility = VisibilityFor.When(ring.IsActive);
        cancel.Visibility = VisibilityFor.When(model.CanCancel);
        ShowAction(retry, model.State is MusicAlbumState.Failed or MusicAlbumState.Cancelled, model.CanLoad);
        refresh.IsEnabled = model.CanLoad;
        ShowAction(editions, album is not null && model.State != MusicAlbumState.Choosing, model.CanLoad);
        showTracks.Visibility = VisibilityFor.When(album?.Discs.Any(x => x.Tracks.Length > 0) == true);
        confirmActions.Visibility = VisibilityFor.When(model.State == MusicAlbumState.Preview);
        confirm.IsEnabled = model.CanConfirm;
        addRelated.IsEnabled = model.CanAddRelated;
        addRelated.Style = model.CanConfirm
            ? null
            : (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        ShowAction(savePending, model.PendingReference is not null && model.Preview is null, model.CanSavePending);
        selectionRows.Show(model.UserLinks, model.CanLoad, model.CanRestoreAutomatic);
        ShowAction(reject, model.Displayed is not null || model.SavedUserTargetId is not null, model.CanUnlink);
        reject.Content = model.RelatedSelection
            ? "移除相关发行版"
            : model.Displayed is null || model.State == MusicAlbumState.Ready ? "取消关联" : "排除此发行版";
        candidateSection.Visibility = VisibilityFor.When(model.State == MusicAlbumState.Choosing ||
            model.State == MusicAlbumState.Failed && source is not null);
        search.IsEnabled = searchQuery.IsEnabled = model.CanLoad;
    }

    private void RenderReleaseFacts(MusicBrainzAlbum? album, BangumiSubjectDetails? source)
    {
        releaseFacts.Children.Clear();
        releaseLine.Text = "";
        if (album is null)
        {
            releaseLine.Text = source?.ReleaseDate ?? "";
            MusicDetailFormatting.AddFact(releaseFacts, "目录编号",
                string.Join(" / ", source?.MusicFacts?.CatalogNumbers ?? []));
        }
        else
        {
            var release = album.Release;
            MusicDetailFormatting.AddFact(releaseFacts, "版本", release.Disambiguation);
            var allDigital = album.Discs.Length > 0 && album.Discs.All(x => x.Format == "Digital Media");
            var formats = album.Discs.Select(x => x.Format).Where(x => x.Length > 0).Distinct()
                .Select(x => x == "Digital Media" ? "数字发行" : x);
            releaseLine.Text = string.Join(" · ",
                new[] { release.Date, Country(release.Country), string.Join(" / ", formats),
                album.Discs.Length + (allDigital ? " 组曲目" : " 碟"), album.Discs.Sum(x => x.Tracks.Length) + " 首" }
                    .Where(x => !string.IsNullOrWhiteSpace(x)));
            MusicDetailFormatting.AddFact(releaseFacts, "厂牌",
                string.Join(" / ", release.Labels.Select(x => x.Name).Where(x => x.Length > 0).Distinct()));
            MusicDetailFormatting.AddFact(releaseFacts, "目录编号",
                string.Join(" / ", release.Labels.Select(x => x.CatalogNumber).OfType<string>().Distinct()));
        }
        releaseFacts.Visibility = VisibilityFor.When(releaseFacts.Children.Count > 0);
        releaseLine.Visibility = VisibilityFor.When(releaseLine.Text.Length > 0);
    }

    private void RenderCandidates()
    {
        candidates.Children.Clear();
        if (shownMatch is null || model.Matching is not { } matching) return;
        foreach (var candidate in shownMatch.Search.Candidates)
        {
            var evidence = matching.Assess(candidate);
            var card = new StackPanel { Spacing = 6 };
            var name = Text(18, candidate.Title);
            name.FontWeight = FontWeights.SemiBold;
            name.MaxLines = 2;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            card.Children.Add(name);
            card.Children.Add(Text(14, EditionInfo(candidate)));
            var catalogues = string.Join(" / ",
                candidate.Labels.Select(x => x.CatalogNumber).Where(x => x is not null).Distinct());
            if (catalogues.Length > 0) card.Children.Add(Text(14, "目录编号 · " + catalogues));
            if (candidate.Barcode is { } barcode) card.Children.Add(Text(14, "条码 · " + barcode));
            if (candidate.Artist.Length > 0) card.Children.Add(Text(14, candidate.Artist));
            if (candidate.Status.Length > 0)
                card.Children.Add(Text(13, candidate.Status switch
                { "Official" => "正式发行", "Pseudo-Release" => "曲目别名版本", "Bootleg" => "非官方发行", _ => candidate.Status }));
            if (evidence.HasConflict)
            {
                var warning = Text(13, "发行信息有差异，请核对后选择");
                warning.Opacity = .8;
                card.Children.Add(warning);
            }
            if (shownMatch.Decisions?.Rejects(MediaIdentityDecisionRules.Target(candidate.Id)) == true)
                card.Children.Add(Text(13, "已排除自动关联 · 可手动核对"));
            card.Children.Add(new SmoothExpander
            {
                Header = "匹配依据",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = Text(13, string.Join("\n", evidence.Evidence))
            });
            card.Children.Add(Button("查看此发行版与曲目", async (_, _) => await model.PreviewAsync(candidate.Id),
                "MusicEdition-" + candidate.Id));
            candidates.Children.Add(new Border
            {
                Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SurfaceStyle"],
                Padding = new(16),
                Child = card
            });
        }
    }

    private void RenderDiscs(MusicBrainzAlbum? album)
    {
        discs.Children.Clear();
        personnel.Children.Clear();
        credits.Visibility = VisibilityFor.When(album?.Credits.Length > 0);
        if (album is null) return;

        Func<MusicBrainzReference, Task>? navigate = entityView is null ? null : OpenEntityAsync;
        if (album.Credits.Length > 0)
            personnel.Children.Add(MusicDetailFormatting.Credits(album.Credits, navigate, album: true));

        foreach (var disc in album.Discs)
        {
            var expander = Expand(DiscHeading(disc));
            AutomationProperties.SetAutomationId(expander, "MusicDisc-" + disc.Position);
            expander.Expanding += (_, _) => expander.Content ??= new MusicDiscTracks(disc, navigate);
            if (disc.Position == 1)
            {
                expander.Content = new MusicDiscTracks(disc, navigate);
                expander.IsExpanded = true;
            }
            discs.Children.Add(expander);
        }
    }

    private static string DiscHeading(MusicBrainzDisc disc)
    {
        bool digital = disc.Format == "Digital Media";
        var number = digital ? $"曲目组 {disc.Position}" : $"碟 {disc.Position}";
        var title = disc.Title.Length > 0 ? " · " + disc.Title : "";
        var format = digital ? "数字发行" : disc.Format;
        return $"{number}{title} · {format} · {disc.Tracks.Length} 首";
    }

    private void RenderSources(MusicBrainzAlbum? album, BangumiRelationItem? item)
    {
        sourceBody.Children.Clear();
        sourceBody.Children.Add(Text(14, "作品关系与简介 · Bangumi"));
        if (item is not null)
            sourceBody.Children.Add(SourceLink("Bangumi 原条目", item.Url, bangumiLink, status, SourceFailure));
        if (album is not null)
        {
            sourceBody.Children.Add(Text(14, "发行版、曲目与制作人员 · MusicBrainz"));
            sourceBody.Children.Add(MusicLink("MusicBrainz 发行版", album.Url));
            if (album.Release.ReleaseGroupId is { } group)
                sourceBody.Children.Add(MusicLink("MusicBrainz 专辑组",
                    new MusicBrainzReference(MusicBrainzEntityKind.ReleaseGroup, group).Url));
            sourceBody.Children.Add(coverCredit);
        }
    }

    private void RenderEvidence()
    {
        rawBody.Children.Clear();
        var item = model.Item;
        var album = model.Displayed?.Album;
        var source = model.RelatedSelection ? null : model.SourceDetails?.Details;
        if (!string.IsNullOrWhiteSpace(model.SelectionReason))
            rawBody.Children.Add(Text(13, model.SelectionReason));
        rawBody.Children.Add(Text(14, "Bangumi 原始关系 · " + (item?.Relation ?? "未标明")));
        if (RelationEvidence is { Length: > 0 }) rawBody.Children.Add(Text(14, RelationEvidence));
        if (source?.MusicFacts is { } facts)
        {
            if (facts.CatalogNumbers.Length > 0)
                rawBody.Children.Add(Text(14, "Bangumi 目录编号 · " + string.Join(" / ", facts.CatalogNumbers)));
            foreach (var reference in facts.ExternalIds)
                rawBody.Children.Add(MusicLink("来源提供的 MusicBrainz " + reference.Kind, reference.Url));
        }
        if (model.Assessment is { } assessment)
            rawBody.Children.Add(Text(14, string.Join(" · ", assessment.Evidence)));
        if (album is not null)
        {
            if (album.Release.Barcode is { } barcode)
                rawBody.Children.Add(Text(14, "MusicBrainz 条码 · " + barcode));
            if (album.Release.TextLanguage is not null || album.Release.TextScript is not null)
                rawBody.Children.Add(Text(14, "曲目文字 · " + string.Join(" / ", new[]
                {
                    album.Release.TextLanguage is { } language ? MusicDetailFormatting.Language(language) : null,
                    album.Release.TextScript
                }.OfType<string>())));
            if (album.Release.Packaging is { } packaging && packaging != "None")
                rawBody.Children
                    .Add(Text(14, "包装 · " + MusicDetailFormatting.Packaging(packaging) + "（" + packaging + "）"));
            foreach (var release in album.Release.ReleaseEvents)
                if (release.Date is not null || release.Country is not null)
                    rawBody.Children.Add(Text(14, "发行地区与日期 · " + string.Join(" · ", new[]
                    {
                        Country(release.Country),
                        release.Date
                    }.OfType<string>())));
        }
    }

    private Task SearchAsync()
    {
        if (MusicBrainzReference.TryParse(searchQuery.Text.Trim(), out var reference)
            && reference!.Kind is not (MusicBrainzEntityKind.Release or MusicBrainzEntityKind.ReleaseGroup))
        {
            status.Text = "查找专辑请填写发行版或专辑组链接；作品、录音和音乐家链接用于来源核对。";
            status.Visibility = Visibility.Visible;
            return Task.CompletedTask;
        }
        return model.SearchAsync(searchQuery.Text);
    }

    private ExternalLinkButton MusicLink(string name, string url) =>
        SourceLink(name, url, ExternalLinkButton.OpenMusicBrainzAsync, status, SourceFailure);

    private const string SourceFailure = "未能打开来源网页，请稍后重试。";

    private static string? Country(string? value) => value switch
    {
        "JP" => "日本",
        "US" => "美国",
        "DE" => "德国",
        "XW" => "全球",
        _ => value
    };

    private static string EditionInfo(MusicBrainzReleaseCandidate release) => string.Join(" · ", new[]
    {
        release.Date, Country(release.Country), release.Disambiguation,
        release.MediaFormats.Length > 0
            ? string.Join(" / ", release.MediaFormats.Select(x => x == "Digital Media" ? "数字发行" : x))
            : null,
        release.DiscCount is { } n
            ? n + (release.MediaFormats.Length > 0 && release.MediaFormats.All(x => x == "Digital Media")
                ? " 组曲目"
                : " 碟")
            : null,
        release.TrackCount is { } t ? t + " 首" : null,
        release.Packaging is { } packaging && packaging != "None" ? MusicDetailFormatting.Packaging(packaging) : null
    }.Where(x => !string.IsNullOrWhiteSpace(x)));

    internal override Task RefreshAsync() => EntityActive
        ? entityView?.RefreshAsync() ?? Task.CompletedTask
        : model.RefreshAsync();

    internal override void Cancel()
    {
        if (EntityActive) entityView?.Cancel();
        else model.Cancel();
    }

    private async Task OpenEntityAsync(MusicBrainzReference reference)
    {
        if (!Active || entityView is null || !MusicBrainzReference.ValidId(reference.Id)
            || reference.Kind is not (MusicBrainzEntityKind.Work or MusicBrainzEntityKind.Artist or
                MusicBrainzEntityKind.Recording))
            return;
        entityReturnOffset = scroll.VerticalOffset;
        position.Cancel();
        listening.Cancel();
        scroll.Visibility = Visibility.Collapsed;
        entityView.Visibility = Visibility.Visible;
        await entityView.OpenAsync(reference);
    }

    private void ReturnFromEntity()
    {
        if (!Active || entityView is null) return;
        entityView.Visibility = Visibility.Collapsed;
        scroll.Visibility = Visibility.Visible;
        position.Restore(entityReturnOffset);
        InteractionMotion.EnterPage(scroll);
    }

    internal override bool GoBack() => EntityActive && entityView?.GoBack() == true;

    protected override void OnLeave()
    {
        InteractionMotion.StopPage(scroll);
        position.Cancel();
        model.Deactivate();
        listening.Deactivate();
        entityView?.Deactivate();
        if (entityView is not null) entityView.Visibility = Visibility.Collapsed;
        artwork.Show();
        ring.IsActive = false;
    }

    protected override void Release()
    {
        model.PropertyChanged -= StateChanged;
        model.Dispose();
        listening.Dispose();
        entityView?.Dispose();
        cover.Pipeline = null;
    }
}
