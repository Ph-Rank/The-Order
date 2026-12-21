using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using TheOrder.Presentation;

using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

// All content participates in the host's single outer ScrollViewer.
public sealed partial class BookPublicationView : StackPanel, IDisposable
{
    private readonly List<Button> savedActions = [];
    private readonly BookDetailsViewModel model;
    private readonly BookReadingView reading;
    private BookPage? shown;
    private bool readingAllowed;
    private bool syncing, disposed;
    private long renderVersion;

    internal BookPublicationView(RelatedMediaReaders readers)
    {
        model = new(readers.Subjects, readers.Books, readers.BookRelations);
        reading = new(readers.AniList, readers.Subjects);
        InitializeComponent();
        ActionHeading(section, "\uE8F1");
        Children.Insert(0, reading);
        searchForm.SizeChanged += (_, _) => ArrangeSearchForm();
        ArrangeSearchForm();

        section.Expanding += async (_, _) =>
        {
            if (!syncing) await model.ExpandAsync();
        };
        section.Collapsed += (_, _) =>
        {
            if (!syncing) model.Collapse();
        };
        relations.Expanding += async (_, _) =>
        {
            if (!syncing) await model.LoadRelationsAsync();
        };
        back.Click += (_, _) => GoBack();
        cancel.Click += (_, _) => model.Cancel();
        reloadSaved.Click += async (_, _) => await model.ReloadBindingsAsync();
        refreshRelations.Click += async (_, _) => await model.LoadRelationsAsync(true);
        search.Click += async (_, _) => await SearchAsync();
        next.LoadNext = model.NextAsync;
        confirm.Click += async (_, _) => await model.ConfirmAsync();
        refreshPreview.Click += async (_, _) =>
        {
            if (model.Page.Preview is { } preview)
                await model.PreviewAsync(preview.Publication.Id, true);
        };
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Deactivate();
        };
        model.PropertyChanged += StateChanged;
        Render();
    }

    public void SetSource(BangumiSubjectDetails? bangumi, AniListDetails? currentAniList,
        bool bridgeTrusted, bool linksAllowed = true)
    {
        readingAllowed = linksAllowed;
        model.SetSource(bangumi, currentAniList, bridgeTrusted);
    }

    private void StateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!disposed) Render();
    }

    private void Render()
    {
        renderVersion++;
        var page = model.Page;
        Visibility = VisibilityFor.When(page.Source is not null);
        syncing = true;
        section.IsExpanded = model.Expanded;
        syncing = false;
        if (page.Source is not { } source)
        {
            if (shown is not null)
            {
                shown = null;
                reading.SetSource(null, null, null);
                facts.Children.Clear();
                rawBody.Children.Clear();
                RenderRelations();
                RenderCandidates(0);
                RenderSaved();
                RenderPreview();
            }
            return;
        }
        var previous = shown?.Source?.Fingerprint == source.Fingerprint ? shown : null;
        shown = page;
        bool factsChanged = previous is null || !ReferenceEquals(previous.Bangumi, page.Bangumi)
            || !ReferenceEquals(previous.AniList, page.AniList);
        if (factsChanged || readingAllowed != (reading.Visibility == Visibility.Visible))
            reading.SetSource(readingAllowed ? source : null, page.ReadingAniList, page.Bangumi);
        if (previous is null) ResetSearch(page);
        if (factsChanged) RenderFacts();
        RenderHeader(page, source);
        UpdateCards(previous, page);
        UpdateActions(page);
    }

    private void ResetSearch(BookPage page)
    {
        queryTitle.Text = MediaFields.Prefix(page.DefaultTitle, 200);
        queryIsbn.Text = page.DefaultIsbn;
        syncing = true;
        raw.IsExpanded = false;
        relations.IsExpanded = page.Relations is not null;
        ndl.IsExpanded = page.Search is not null;
        syncing = false;
    }

    private void RenderHeader(BookPage page, BookSource source)
    {
        heading.Text = page.Bangumi is { } titleSource
            ? ContentLanguage.BangumiTitle(titleSource).Text
            : page.AniList is { } aniTitle ? ContentLanguage.AniListTitle(aniTitle.Media).Text : source.Title;
        heading.Visibility = VisibilityFor.When(model.CanBack);
        identity.Text = source.Identity.Provider + (source.Identity.Level == BookEntityLevel.Unknown
            ? ""
            : " · " + LevelName(source.Identity.Level));
        ShowText(incoming, page.Incoming);
        ShowText(message, model.Message);
        ShowText(chapterNotice, page.ChapterDirectoryNotice);
        ShowText(relationNotice, page.RelationsNotice);
        ShowText(searchNotice, page.SearchNotice);
        relations.Visibility = VisibilityFor.When(source.Identity.Provider == "Bangumi");
    }

    // A changed source rebuilds the page. When appending results, keep the existing
    // buttons (including keyboard focus) if every earlier publication is unchanged.
    private void UpdateCards(BookPage? previous, BookPage page)
    {
        if (previous is null || !ReferenceEquals(previous.Relations, page.Relations))
        {
            RenderRelations();
            if (page.Relations is not null) InteractionMotion.RevealContent(relationCards, .72f);
        }
        var newCandidates = !ReferenceEquals(previous?.Candidates, page.Candidates);
        var newPreview = previous is null || !ReferenceEquals(previous.Preview, page.Preview);
        if (newCandidates)
        {
            var start = previous?.Candidates is { Length: > 0 } prior && page.Candidates.AsSpan().StartsWith(prior)
                ? prior.Length
                : 0;
            RenderCandidates(start);
            if (start == 0 && page.Candidates.Length > 0)
                InteractionMotion.RevealContent(candidateCards, .72f);
        }
        if (newPreview)
        {
            RenderPreview();
            if (page.Preview is not null)
                InteractionMotion.EnterPage(previewBody);
            else InteractionMotion.StopPage(previewBody);
        }
        if (newCandidates || newPreview || !ReferenceEquals(previous?.Bindings, page.Bindings))
            RenderSaved();
    }

    private void UpdateActions(BookPage page)
    {
        ShowAction(back, model.CanBack, model.CanBack);
        cancel.Visibility = VisibilityFor.When(model.IsBusy);
        ShowAction(reloadSaved, page.Bindings.Length > 0 || !page.BindingsLoaded ||
            model.State is MetadataState.Failed or MetadataState.Cancelled, model.CanLoad);
        relations.IsEnabled = ndl.IsEnabled = model.CanLoad;
        foreach (var button in relationCards.Children.OfType<Button>().Concat(candidateCards.Children.OfType<Button>())
            .Concat(savedActions))
            button.IsEnabled = model.CanLoad;
        search.IsEnabled = queryTitle.IsEnabled = queryIsbn.IsEnabled = refreshRelations.IsEnabled = model.CanLoad;
        next.Update(page.Search?.Page.NextStart, !model.CanLoad);
        ShowAction(confirm, page.Preview is not null, model.CanConfirm);
        ShowAction(refreshPreview, page.Preview is not null, model.CanLoad);
        confirmation.Text = page.PreviewIsBound ? "已保存此出版版本。" : page.ConfirmationBlock;
        confirmation.Visibility = VisibilityFor.When(page.Preview is not null && confirmation.Text.Length > 0);
    }

    private void RenderFacts()
    {
        facts.Children.Clear();
        rawBody.Children.Clear();
        if (model.Page.Source is not { } source) return;
        void AddCounts(int? volumes, int? chapters)
        {
            var parts = new List<string>(2);
            if (volumes > 0) parts.Add($"{volumes} 卷");
            if (chapters > 0) parts.Add($"{chapters} 话");
            Fact(facts, "卷 / 话数", string.Join(" · ", parts));
        }

        Fact(facts, "原标题", source.OriginalTitle);
        Fact(facts, "类型", FormatName(source.Format));
        Fact(rawBody, "数据来源", source.Identity.Provider);
        Fact(rawBody, "条目编号", source.Identity.Id);
        Fact(rawBody, "记录层级", LevelName(source.Identity.Level));
        if (model.Page.Bangumi is { } bg)
        {
            var b = bg.BookFacts;
            Fact(facts, "发行日期", bg.ReleaseDate);
            if (b is not null)
            {
                Fact(facts, "作者 / 原作", b.Authors);
                Fact(facts, "作画 / 插画", b.Illustrators);
                Fact(facts, "出版社", b.Publishers);
                Fact(facts, "连载刊物", b.Magazines);
                Fact(facts, "文库 / 丛书", b.Imprints);
                Fact(facts, "卷次", b.Volume);
                AddCounts(b.Volumes, b.Chapters);
                Fact(facts, "ISBN", b.Isbns);
                if (b.RawFacts.Length > 0) rawBody.Children.Add(SectionTitle("Bangumi 原始字段"));
                foreach (var item in b.RawFacts) Fact(rawBody, item.Name, item.Values);
            }
            rawBody.Children.Add(SourceLink("Bangumi 书籍资料", bg.Url, false));
        }
        else
        {
            if (model.Page.AniList is { } ani)
            {
                foreach (var group in ani.Staff.GroupBy(x => x.Role))
                    Fact(facts, RoleName(group.Key),
                        group.Select(x => ContentLanguage.Person(x.Person, "Staff").Text).Distinct().ToArray());
                Fact(facts, "开始日期", ani.Media.StartDate);
                AddCounts(ani.Media.Volumes, ani.Media.Chapters);
                rawBody.Children.Add(SourceLink("AniList 书籍资料", ani.Media.Url, false));
                if (ani.Staff.Length > 0) rawBody.Children.Add(SectionTitle("人员职责原文"));
                foreach (var group in ani.Staff.GroupBy(x => x.Role))
                    Fact(rawBody, group.Key, group.Select(x => x.Person.NativeName.Length > 0
                        ? x.Person.NativeName
                        : x.Person.Name).Distinct().ToArray());
            }
            rawBody.Children.Add(Text(13, "尚无已确认的 Bangumi 对应编号，因此只展示当前 AniList 条目的书籍资料。"));
        }
    }

    private void RenderRelations()
    {
        relationCards.Children.Clear();
        foreach (var item in model.Page.Relations?.Snapshot.Items.Where(x => x.Kind == BangumiRelationKind.Book) ?? [])
        {
            var button = Card(item.Title,
                "→ " + item.Relation + (item.OriginalTitle.Length > 0 && item.OriginalTitle != item.Title
                ? " · " + item.OriginalTitle
                : ""));
            AutomationProperties.SetAutomationId(button, "BookOpen-" + item.Id);
            button.Click += async (_, _) => await OpenRelatedVisualAsync(item.Id);
            relationCards.Children.Add(button);
        }
    }

    private void RenderCandidates(int start)
    {
        if (start == 0) candidateCards.Children.Clear();
        foreach (var item in model.Page.Candidates.Skip(start).Select(x => x.Publication))
        {
            var description = string.Join(" · ", new[]
            {
                string.IsNullOrWhiteSpace(item.Volume) ? null : "卷次 " + item.Volume,
                string.IsNullOrWhiteSpace(item.PublicationDate) ? null : "出版 " + item.PublicationDate
            }.Where(x => x is not null));
            var button = Card(item.Title, description);
            if (button.Content is StackPanel card)
            {
                if (item.Publishers.Length > 0)
                    card.Children.Add(Secondary(12, "出版社 · " + string.Join(" / ", item.Publishers)));
                if (item.Isbns.Length > 0)
                    card.Children.Add(Secondary(12, "ISBN " + string.Join(" / ", item.Isbns)));
                if (item.IsAggregate) card.Children.Add(Text(12, "集合记录 · 仅供参考"));
            }
            ToolTipService.SetToolTip(button, item.Title + "\nNDL " + item.Id);
            AutomationProperties.SetAutomationId(button, "BookPreview-" + item.Id);
            button.Click += async (_, _) => await PreviewVisualAsync(item.Id);
            candidateCards.Children.Add(button);
            if (start > 0) InteractionMotion.RevealContent(button, .72f);
        }
    }

    private void RenderSaved()
    {
        savedBody.Children.Clear();
        savedActions.Clear();
        if (model.Page.Bindings.Length == 0) return;
        savedBody.Children.Add(SectionTitle($"已保存的出版版本 · {model.Page.Bindings.Length}"));
        foreach (var binding in model.Page.Bindings)
        {
            var row = new StackPanel { Spacing = 6 };
            var publication = model.Page.Preview?.Publication is { } preview && preview.Id == binding.PublicationId
                ? preview
                : model.Page.Candidates.FirstOrDefault(x => x.Publication.Id == binding.PublicationId)?.Publication;
            row.Children.Add(Text(14, publication?.Title ?? $"NDL 出版记录 {binding.PublicationId}"));
            if (binding.NeedsReview) row.Children.Add(Text(12, "来源资料或层级已变化 · 原关联保留，请重新核对"));
            if (publication is not null)
                row.Children.Add(Secondary(12, string.Join(" · ", new[]
                {
                    publication.Volume,
                    publication.PublicationDate,
                    string.Join(" / ", publication.Publishers)
                }.Where(x => !string.IsNullOrWhiteSpace(x)))));
            var load = Button("查看版本");
            var forget = Button("解除关联");
            AutomationProperties.SetAutomationId(load, "BookSaved-" + binding.PublicationId);
            AutomationProperties.SetAutomationId(forget, "BookForget-" + binding.PublicationId);
            ToolTipService.SetToolTip(load, $"NDL {binding.PublicationId}\n确认于 {binding.ConfirmedAtUtc
                .ToLocalTime():yyyy-MM-dd}");
            load.Click += async (_, _) => await PreviewVisualAsync(binding.PublicationId);
            forget.Click += async (_, _) => await model.ForgetAsync(binding.PublicationId);
            savedActions.Add(load);
            savedActions.Add(forget);
            var buttons = Flow();
            buttons.Children.Add(load);
            buttons.Children.Add(forget);
            row.Children.Add(buttons);
            savedBody.Children.Add(row);
        }
    }

    private void RenderPreview()
    {
        previewBody.Children.Clear();
        if (model.Page.Preview is not { } result) return;
        var p = result.Publication;
        var localizedTitle = ContentLanguage.PublicationTitle(p);
        previewBody.Children.Add(SectionTitle("出版版本详情"));
        previewBody.Children.Add(Text(18, localizedTitle.Text));
        var languageInfo = new ContentLanguageInfo();
        languageInfo.Show(localizedTitle);
        previewBody.Children.Add(languageInfo);
        if (p.IsAggregate) previewBody.Children.Add(Text(13, "集合 / 汇总记录 · 不可确认为独立出版物"));
        Fact(previewBody, "卷次 / 版次",
            string.Join(" · ", new[] { p.Volume, p.Edition }.Where(x => !string.IsNullOrWhiteSpace(x))));
        Fact(previewBody, "出版日期", p.PublicationDate);
        Fact(previewBody, "出版社", p.Publishers);
        Fact(previewBody, "文库 / 丛书", p.BibliographicSeries);
        Fact(previewBody, "作者等（原文）", p.CreatorStatements);
        Fact(previewBody, "ISBN", p.Isbns);
        Fact(previewBody, "套装 ISBN", p.SetIsbns);
        Fact(previewBody, "语言", p.Languages.Select(LanguageName).ToArray());
        var source = new StackPanel { Spacing = 8 };
        Fact(source, "NDL 编号", p.Id);
        Fact(source, "记录类型", p.IsAggregate ? "集合 / 汇总记录" : "独立出版物");
        source.Children.Add(Text(12, "NDL · " + p.License));
        source.Children.Add(SourceLink("NDL 原始记录", p.Url, true));
        var provenance = Expand("此版本的资料来源");
        provenance.Content = source;
        previewBody.Children.Add(provenance);
        var warning = BookDetailsViewModel.Notice("", result.IsStale, result.Warning);
        if (warning.Length > 0) previewBody.Children.Add(Text(13, warning));
    }

    private ExternalLinkButton SourceLink(string text, string url, bool isNdl)
    {
        var link = new ExternalLinkButton { Content = text };
        link.Click += async (_, _) =>
        {
            var expected = model.Page.Source?.Fingerprint;
            var version = model.Version;
            try
            {
                bool valid = isNdl ? model.Page.Preview?.Publication is { } p && BookValidation.NdlId(p.Id) &&
                    url == p.Url
                    : model.Page.Bangumi is { } b ? url == b.Url : model.Page.AniList is { } a && url == a.Media.Url;
                if (!valid || !await Windows.System.Launcher.LaunchUriAsync(new Uri(url)))
                    throw new InvalidOperationException();
            }
            catch
            {
                if (!disposed && model.Expanded && model.Page.Source?.Fingerprint == expected &&
                    model.Version == version)
                {
                    message.Text = "原始来源暂时无法打开，请稍后重试。";
                    message.Visibility = Visibility.Visible;
                }
            }
        };
        return link;
    }

    private async void OnSearchKey(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Enter) return;
        args.Handled = true;
        await SearchAsync();
    }

    private Task SearchAsync() => model.SearchAsync(queryTitle.Text, queryIsbn.Text);

    private async Task PreviewVisualAsync(string id)
    {
        var source = model.Page.Source?.Fingerprint;
        var operation = model.PreviewAsync(id);
        var version = model.Version;
        await operation;
        bool Accept() => !disposed && model.Version == version
            && model.Expanded && model.Page.Source?.Fingerprint == source && model.Page.Preview?.Publication.Id == id;
        if (Accept()) Bring(previewBody, Accept);
    }

    private async Task OpenRelatedVisualAsync(string id)
    {
        var operation = model.OpenRelatedAsync(id);
        var version = model.Version;
        await operation;
        if (!disposed && model.Version == version && model.Expanded
            && model.Page.Source?.Identity is { Provider: "Bangumi" } source && source.Id == id)
            FocusHeading();
    }

    public bool GoBack()
    {
        var result = model.GoBack();
        if (result) FocusHeading();
        return result;
    }

    private void Bring(FrameworkElement element, Func<bool>? accept = null)
    {
        var version = renderVersion;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!disposed && version == renderVersion && element.IsLoaded && (accept is null || accept()))
            {
                UpdateLayout();
                element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            }
        });
    }

    private void FocusHeading()
    {
        var version = renderVersion;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!disposed && version == renderVersion)
            {
                section.StartBringIntoView();
                if (back.Visibility == Visibility.Visible)
                    back.Focus(FocusState.Programmatic);
                else section.Focus(FocusState.Programmatic);
            }
        });
    }

    public void Cancel() => model.Cancel();
    public void Deactivate() => model.Deactivate();

    public void Dispose()
    {
        if (disposed) return;
        Deactivate();
        disposed = true;
        reading.Dispose();
        model.PropertyChanged -= StateChanged;
        model.Dispose();
    }

    private static string LevelName(BookEntityLevel value) => value switch
    {
        BookEntityLevel.Series => "系列",
        BookEntityLevel.Volume => "单卷",
        BookEntityLevel.Publication => "出版物",
        BookEntityLevel.Aggregate => "集合",
        _ => "层级未注明"
    };

    private static string FormatName(string value) => value switch
    {
        "MANGA" => "漫画",
        "NOVEL" => "小说",
        "ONE_SHOT" => "短篇漫画",
        _ => value
    };

    private static string LanguageName(string value) => value switch
    {
        "jpn" => "日语",
        "eng" => "英语",
        "chi" or "zho" => "中文",
        "kor" => "韩语",
        "fre" or "fra" => "法语",
        "ger" or "deu" => "德语",
        "und" => "未注明",
        _ => value
    };

    private static string RoleName(string value) => value switch
    {
        "Story" => "故事",
        "Art" => "作画",
        "Story & Art" or "Story and Art" => "故事 / 作画",
        "Original Creator" => "原作",
        "Illustration" or "Illustrations" => "插画",
        "Character Design" => "角色设计",
        "Translation" or "Translator" => "翻译",
        _ => value
    };

    private void ArrangeSearchForm()
    {
        var narrow = searchForm.ActualWidth < 620;
        Grid.SetColumnSpan(queryTitle, narrow ? 3 : 1);
        queryIsbn.StackTrailing(narrow, spanBoth: true);
        Grid.SetRow(search, narrow ? 1 : 0);
    }

    private static void Fact(StackPanel target, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var row = new Grid { ColumnSpacing = 14 };
        row.DefineColumns(new(96), ResponsiveGrid.Star);
        var label = Secondary(13, name);
        var content = Text(14, value);
        content.MaxWidth = 850;
        content.HorizontalAlignment = HorizontalAlignment.Left;
        row.Children.Add(label);
        Grid.SetColumn(content, 1);
        row.Children.Add(content);
        target.Children.Add(row);
    }

    private static void Fact(StackPanel target, string name, IReadOnlyList<string> values)
    {
        if (values.Count > 0) Fact(target, name, string.Join(" / ", values));
    }

    private static TextBlock Secondary(double size, string value)
    {
        var text = Text(size, value);
        text.Opacity = .75;
        return text;
    }

    private static TextBlock SectionTitle(string value)
    {
        var text = Text(16, value);
        text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        return text;
    }

    private static TagFlowPanel Flow() => new()
    {
        HorizontalSpacing = 10,
        VerticalSpacing = 8,
        MaximumItemWidth = 340,
        CenterInlineItems = false
    };

    private static Button Card(string title, string subtitle)
    {
        var name = Text(15, title);
        name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        name.MaxLines = 3;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var text = new StackPanel { Spacing = 6, IsHitTestVisible = false, Children = { name } };
        if (!string.IsNullOrWhiteSpace(subtitle)) text.Children.Add(Text(13, subtitle));
        var button = new Button
        {
            Content = text,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["RelatedCardStyle"]
        };
        ToolTipService.SetToolTip(button, title + (subtitle.Length == 0 ? "" : "\n" + subtitle));
        AutomationProperties.SetName(button, title + (subtitle.Length == 0 ? "" : "，" + subtitle));
        return button;
    }
}
