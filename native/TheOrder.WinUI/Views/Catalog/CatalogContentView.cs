using Microsoft.UI.Xaml.Media;
using TheOrder.Domain;
using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

public sealed partial class CatalogContentView : StackPanel, IImageHost
{
    public IImagePipeline Images { get; private set; } = null!;
    public Func<CatalogEntityRef, Task>? Browse { get; private set; }
    public Func<string, Task>? OpenLink { get; private set; }
    public UIElement? Sources { get; set; }
    public UIElement? BeforeTags { get; set; }
    internal ContentControl? SupplementalHost { get; set; }
    private CatalogReleasesView releases = null!;
    private readonly StackPanel supplemental = new() { Spacing = 10 };
    private readonly SmoothExpander moreInformation = Expand("更多资料");
    private ContentLanguageInfo? languageInfo;

    internal WorkMetadata? RenderedWork { get; private set; }
    private ContentLanguagePreference? renderedLanguage;

    internal void Configure(IImagePipeline images, ICatalogReleaseReader reader,
        Func<long> generation, Func<CatalogEntityRef, Task> navigate, Func<string, Task> open)
    {
        Images = images;
        Browse = navigate;
        OpenLink = open;
        releases = new(reader, generation, open);
    }

    internal void DisposeReleases() => releases.Dispose();

    private readonly List<(string Kind, CoverPresenter View)> artwork = [];

    public CatalogContentView()
    {
        Spacing = 22;
        moreInformation.Content = supplemental;
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) releases.Model.Deactivate();
        };
    }

    private static TextBlock Caption(string text, double size = 14) => new()
    {
        Text = text,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private static StackPanel Section(string title) => new()
    {
        Spacing = 10,
        Children =
        {
            new TextBlock
            {
                Text = title,
                Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SectionTitleStyle"]
            }
        }
    };

    private HyperlinkButton Link(CatalogEntityRef entity)
    {
        var b = new HyperlinkButton
        {
            Content = entity.Name,
            FontSize = 15,
            Padding = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, entity.Name + UiText.Get("，资料详情"));
        b.IsEnabled = CatalogIds.IsNextMoe(entity.Id);
        b.Click += async (_, _) =>
        {
            if (Browse is not null) await Browse(entity);
        };
        return b;
    }

    private MarkdownView Markdown(string text) => new() { Text = text, Images = Images, OpenLink = OpenLink };

    // The caller only animates when the visible projection actually changed.
    public bool SetWork(WorkMetadata? work)
    {
        if (releases.Model.WorkId != work?.Id) moreInformation.IsExpanded = false;
        releases.Model.SetSource(work?.Id);
        if (ReferenceEquals(RenderedWork, work) && renderedLanguage == ContentLanguage.Current) return false;

        supplemental.Children.Clear();
        languageInfo = null;
        artwork.Clear();
        if (SupplementalHost is { } host) host.Visibility = Visibility.Collapsed;

        // Keep the active video host attached while rebuilding the surrounding sections.
        // Otherwise an unrelated metadata response would interrupt playback.
        for (int i = Children.Count - 1; i >= 0; i--)
            if (!ReferenceEquals(Children[i], BeforeTags)) Children.RemoveAt(i);

        if (work is null)
            Children.Insert(0, Text(15, UiText.Get("尚未关联作品。可在更多操作中重新识别。")));
        else
            Render(work);
        RenderedWork = work;
        renderedLanguage = ContentLanguage.Current;
        return true;
    }

    private void Render(WorkMetadata original)
    {
        var synopsis = ContentLanguage.CatalogSynopsis(original);
        var work = CatalogLanguage.Project(original, synopsis);
        int index = 0;
        foreach (var row in CompanyAndSeriesLinks(work.Presentation)) Children.Insert(index++, row);
        Children.Insert(index, Overview(work));

        supplemental.Children.Add(releases);
        languageInfo = new ContentLanguageInfo();
        var identity = new ContentIdentity("NextMoe", "Work", original.Id);
        var title = original.OriginalTitle.Length > 0 ? original.OriginalTitle : original.Title;
        languageInfo.Show(ContentLanguage.Catalog(identity, "title", original.Presentation?.Names, title),
            synopsis, ContentLanguage.Aliases(identity, original.Aliases));
        supplemental.Children.Add(languageInfo);

        if (BeforeTags is not null && !Children.Contains(BeforeTags)) Children.Add(BeforeTags);
        AddCastAndCredits(work);
        if (Sources is not null) supplemental.Children.Add(Sources);
        if (SupplementalHost is { } host)
        {
            if (!ReferenceEquals(host.Content, moreInformation)) host.Content = moreInformation;
            host.Visibility = Visibility.Visible;
        }
        else Children.Add(moreInformation);
    }

    private IEnumerable<UIElement> CompanyAndSeriesLinks(CatalogPresentation? display)
    {
        if (display is null) yield break;
        if (!display.Series.IsEmpty)
        {
            var series = new TagFlowPanel
            {
                HorizontalSpacing = 6,
                VerticalSpacing = 4,
                Margin = new Thickness(0, 0, 0, -6)
            };
            var seriesLabel = Text(14, UiText.Get("系列 ·"));
            seriesLabel.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MetadataTextStyle"];
            series.Children.Add(seriesLabel);
            foreach (var entity in display.Series) series.Children.Add(Link(entity));
            yield return series;
        }
        foreach (var group in display.Companies.Where(company => company.Relation != "developer")
            .GroupBy(company => CatalogReleaseFacts.CompanyCaption(company.Relation)))
        {
            var organizations = new TagFlowPanel { HorizontalSpacing = 6, VerticalSpacing = 4 };
            organizations.Children.Add(Text(14, UiText.Get(group.Key + " ·")));
            foreach (var company in group) organizations.Children.Add(Link(company));
            yield return organizations;
        }
    }

    private FrameworkElement Overview(WorkMetadata work)
    {
        var intro = Introduction(work.Description);
        if (work.Tags.IsEmpty) return intro;

        var tags = Tags(work);
        Grid.SetRow(tags, 1);
        var overview = new Grid { Children = { intro, tags } };
        overview.DefineRows(GridLength.Auto, GridLength.Auto);
        overview.DefineColumns(ResponsiveGrid.Star, new GridLength(0));
        overview.SizeChanged += (_, args) =>
        {
            var stacked = args.NewSize.Width < 880;
            overview.ColumnDefinitions[1].Width = new GridLength(stacked ? 0 : 320);
            overview.ColumnSpacing = stacked ? 0 : 32;
            overview.RowSpacing = stacked ? 20 : 0;
            tags.StackTrailing(stacked);
        };
        return overview;
    }

    private StackPanel Introduction(string text)
    {
        var intro = Section(UiText.Get("简介"));
        var description = Markdown(string.IsNullOrWhiteSpace(text) ? UiText.Get("暂无本版本简介。") : text);
        description.MaxWidth = 860;
        description.HorizontalAlignment = HorizontalAlignment.Left;
        intro.Children.Add(description);
        return intro;
    }

    private StackPanel Tags(WorkMetadata work)
    {
        const int collapsed = 16;
        var tags = Section(UiText.Get("标签"));
        var flow = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        void AddTags(int count)
        {
            flow.Children.Clear();
            foreach (var name in work.Tags.Take(count))
                flow.Children.Add(CatalogTagChip.Create(name,
                    work.Presentation?.Tags.FirstOrDefault(tag => tag.Name == name), Browse));
        }
        AddTags(collapsed);
        tags.Children.Add(flow);
        if (work.Tags.Length > collapsed)
        {
            var more = new HyperlinkButton
            {
                Content = UiText.Format($"全部 {work.Tags.Length} 个标签"),
                FontSize = 13,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            bool all = false;
            more.Click += (_, _) =>
            {
                all = !all;
                AddTags(all ? 200 : collapsed);
                more.Content = all ? UiText.Get("收起标签") : UiText.Format($"全部 {work.Tags.Length} 个标签");
            };
            tags.Children.Add(more);
        }
        return tags;
    }

    private void AddCastAndCredits(WorkMetadata work)
    {
        var p = work.Presentation;
        var characters = p?.Characters ??
            [.. work.Characters
                .Select(c => new CatalogCharacter(new(CatalogEntityKind.Character, c.Id, c.Name, ImageUrl: c.ImageUrl),
                    c.OriginalName, c.Role, "none",
                    [.. c.VoiceActors.Select(n => new CatalogEntityRef(CatalogEntityKind.CreditName, "", n))]))];
        var creditSections = new StackPanel { Spacing = 10 };
        if (!characters.IsEmpty)
        {
            var section = Section(UiText.Get("角色"));
            var safe = characters.Where(character => character.Spoiler is "" or "none").ToArray();
            if (safe.Length > 0) section.Children.Add(CharacterGrid(safe, work.FetchedAt));
            Children.Add(section);
            var hidden = characters.Where(character => character.Spoiler is not ("" or "none")).ToArray();
            if (hidden.Length > 0)
            {
                var spoilers = new SmoothExpander
                {
                    Header = UiText.Format($"剧透角色（{hidden.Length}）"),
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                spoilers.Expanding += (_, _) => spoilers.Content ??= CharacterGrid(hidden, work.FetchedAt);
                creditSections.Children.Add(spoilers);
            }
        }

        if (p is { Credits.IsEmpty: false })
        {
            var credits = new CreditColumnsPanel();
            foreach (var group in p.Credits)
                if (!CatalogStaffRoles.IsVoiceActing(group.Role, group.RoleKey))
                    credits.Children.Add(Credit(group));
            if (credits.Children.Count > 0)
            {
                var staff = Expand(UiText.Get("制作人员"));
                staff.Content = credits;
                creditSections.Children.Add(staff);
            }
        }
        if (creditSections.Children.Count > 0) Children.Add(creditSections);
    }

    private Border Credit(CatalogCredit group)
    {
        const int preview = 80;
        var role = Text(13, CatalogStaffRoles.Name(group.Role, group.RoleKey));
        role.Opacity = .7;
        role.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var row = new StackPanel { Spacing = 8, Children = { role, People(group.People.Take(preview)) } };
        if (group.People.Length > preview)
        {
            var remaining = new SmoothExpander
            {
                Header = UiText.Format($"另外 {group.People.Length - preview} 人"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            remaining.Expanding += (_, _) => remaining.Content ??= People(group.People.Skip(preview));
            row.Children.Add(remaining);
        }
        return new Border
        {
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CatalogCreditCardStyle"],
            Child = row
        };

        TagFlowPanel People(IEnumerable<CatalogEntityRef> people)
        {
            var flow = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
            foreach (var person in people) flow.Children.Add(Link(person));
            return flow;
        }
    }

    private static string RoleLabel(string? role) => (role ?? "").Trim().ToLowerInvariant() switch
    {
        "main" => UiText.Get("主角"),
        "secondary" => UiText.Get("配角"),
        "appears" or "cameo" => UiText.Get("客串"),
        _ => ""
    };

    private StackPanel CharacterGrid(IEnumerable<CatalogCharacter> characters, string revision)
    {
        var result = new StackPanel { Spacing = 14 };
        var illustrated = new TagFlowPanel();
        var compact = new TagFlowPanel { HorizontalSpacing = 12, VerticalSpacing = 10 };
        foreach (var character in characters.Take(100))
        {
            if (character.Entity.ImageUrl is { Length: > 0 })
                illustrated.Children.Add(PortraitCard(character, revision));
            else
                compact.Children.Add(TextCard(character));
        }
        if (illustrated.Children.Count > 0) result.Children.Add(illustrated);
        if (compact.Children.Count > 0) result.Children.Add(compact);
        return result;
    }

    private Button CharacterLink(CatalogCharacter character, UIElement content)
    {
        var entity = character.Entity;
        var button = new Button
        {
            Content = content,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsEnabled = CatalogIds.IsNextMoe(entity.Id)
        };
        button.Click += async (_, _) =>
        {
            if (Browse is not null) await Browse(entity);
        };
        var title = string.IsNullOrWhiteSpace(character.OriginalName) ? entity.Name : character.OriginalName;
        var tip = string.Join(" · ", new[] { title, RoleLabel(character.Role) }.Where(s => !string.IsNullOrWhiteSpace(s)));
        ToolTipService.SetToolTip(button, tip);
        return button;
    }

    private Border TextCard(CatalogCharacter character)
    {
        var name = Caption(character.Entity.Name);
        name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.MaxLines = 1;
        var button = CharacterLink(character, name);
        button.MinHeight = 0;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        var voices = CompactVoices(character);
        voices.Opacity = 0.76;
        return new Border
        {
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CatalogCreditCardStyle"],
            Width = 172,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(6),
            Child = new StackPanel { Spacing = 3, Children = { button, voices } }
        };
    }

    private StackPanel PortraitCard(CatalogCharacter character, string revision)
    {
        var card = new StackPanel { Width = 122, Spacing = 4, Margin = new Thickness(0, 0, 12, 16) };
        var art = new StackPanel { Spacing = 6 };
        var portrait = new CoverPresenter
        {
            Pipeline = Images,
            FallbackGlyph = "\uE77B",
            SourceKey = ImageAddress.Remote(character.Entity.ImageUrl, revision),
            PreserveEntireImage = true,
            ImageCornerRadius = 6
        };
        artwork.Add(("character", portrait));
        art.Children.Add(new Border
        {
            Width = 122,
            Height = 146,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CatalogThumbnailFrameStyle"],
            Child = portrait
        });
        var charName = Caption(character.Entity.Name);
        charName.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        art.Children.Add(charName);
        card.Children.Add(CharacterLink(character, art));
        if (character.Voices.IsEmpty)
        {
            var noCv = Caption(UiText.Get("未收录声优"), 12);
            noCv.Opacity = 0.65;
            card.Children.Add(noCv);
        }
        else
            foreach (var voice in character.Voices.Take(3))
            {
                if (voice.Id.Length > 0)
                {
                    var link = Link(voice);
                    link.Content = Caption("CV " + voice.Name, 12);
                    link.FontSize = 12;
                    link.Padding = new Thickness(0);
                    link.HorizontalAlignment = HorizontalAlignment.Stretch;
                    link.HorizontalContentAlignment = HorizontalAlignment.Center;
                    card.Children.Add(link);
                }
                else
                {
                    var cv = Caption("CV " + voice.Name, 12);
                    cv.Opacity = 0.82;
                    card.Children.Add(cv);
                }
            }
        return card;
    }

    private TextBlock CompactVoices(CatalogCharacter character)
    {
        var line = Caption(character.Voices.IsEmpty ? UiText.Get("未收录声优") : "", 12);
        line.TextWrapping = TextWrapping.NoWrap;
        line.TextTrimming = TextTrimming.CharacterEllipsis;
        line.MaxLines = 1;
        if (character.Voices.IsEmpty) return line;
        line.Inlines.Clear();
        line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "CV " });
        var first = true;
        foreach (var voice in character.Voices.Take(16))
        {
            if (!first) line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = " / " });
            first = false;
            if (CatalogIds.IsNextMoe(voice.Id))
            {
                var link = new Microsoft.UI.Xaml.Documents.Hyperlink
                {
                    UnderlineStyle = Microsoft.UI.Xaml.Documents.UnderlineStyle.None
                };
                link.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = voice.Name });
                link.Click += async (_, _) =>
                {
                    if (Browse is not null) await Browse(voice);
                };
                line.Inlines.Add(link);
            }
            else line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = voice.Name });
        }
        ToolTipService.SetToolTip(line, "CV " + string.Join(" / ", character.Voices.Select(v => v.Name)));
        return line;
    }

    public static string SiteName(string site) => site switch
    {
        "curated" or "kungal" or "nextmoe" => "KunGal",
        "howlongtobeat" => "HowLongToBeat",
        "bangumi" => "Bangumi",
        "vndb" => "VNDB",
        "erogamescape" => "ErogameScape",
        "dlsite" => "DLsite",
        _ => site
    };
}
