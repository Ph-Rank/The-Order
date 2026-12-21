using System.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using TheOrder.Presentation;

using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

public sealed class MusicListeningView : Grid, IDisposable
{
    private readonly Expander section = Expand("正版收听与购买");
    private readonly StackPanel entries = new() { Spacing = 14 }, saved = new() { Spacing = 6 },
        evidence = new() { Spacing = 8 };
    private readonly Expander sources = Expand("资料与来源");
    private readonly TextBlock status = Text(13);
    private readonly Button load = Button("刷新入口"), cancel = Button("取消");
    private readonly MusicListeningViewModel? model;
    private ContentDialog? dialog;
    private bool disposed;

    internal MusicListeningView(IMusicListeningReader? reader)
    {
        if (reader is not null)
        {
            model = new(reader);
            model.PropertyChanged += Changed;
        }
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(section, "MusicListeningExpand");
        AutomationProperties.SetAutomationId(load, "MusicListeningLoad");
        AutomationProperties.SetAutomationId(sources, "MusicListeningDetails");
        AutomationProperties.SetAutomationId(cancel, "MusicListeningCancel");
        AutomationProperties.SetAutomationId(status, "MusicListeningStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        sources.Content = new StackPanel { Spacing = 12, Children = { load, evidence } };
        ActionHeading(section, "\uE8D6");
        section.Content = new StackPanel { Spacing = 12, Children = { status, entries, saved, cancel, sources } };
        Children.Add(section);
        section.Expanding += async (_, _) =>
        {
            if (model is not null) await model.ExpandAsync();
        };
        section.Collapsed += (_, _) =>
        {
            if (model?.Busy == true) model.Cancel();
        };
        load.Click += async (_, _) =>
        {
            if (model is not null) await model.ExpandAsync(true);
        };
        cancel.Click += (_, _) => model?.Cancel();
        sources.Expanding += (_, _) => RenderEvidence();
    }

    public void SetContext(MusicBrainzReference? reference)
    {
        if (disposed || model is null)
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        if (model.Reference != reference)
        {
            dialog?.Hide();
            section.IsExpanded = sources.IsExpanded = false;
        }
        model.SetContext(reference);
        Visibility = MusicOutlets.Reference(model.Reference) ? Visibility.Visible : Visibility.Collapsed;
    }

    private MusicOutletResult? shownCurrent;
    private MusicDigitalOutletResult? shownDigital;
    private MediaUserLinks? shownChoices;
    private readonly TextBlock empty = Text(13);

    private static bool Useful(MusicOutletLink value) => value.Kind != MusicOutletKind.Information;

    private void Changed(object? sender, PropertyChangedEventArgs args)
    {
        if (disposed || model is null) return;
        status.Text = model.Message;
        status.Visibility = VisibilityFor.When(model.Busy || model.NeedsAttention);
        load.IsEnabled = model.CanLoad;
        cancel.Visibility = VisibilityFor.When(model.Busy);
        empty.Visibility = VisibilityFor.When(!model.Busy && !model.NeedsAttention);
        if (!ReferenceEquals(shownChoices, model.Choices))
        {
            shownChoices = model.Choices;
            saved.Children.Clear();
            RenderSaved();
        }
        if (ReferenceEquals(shownCurrent, model.Current) && ReferenceEquals(shownDigital, model.Digital))
            return;
        shownCurrent = model.Current;
        shownDigital = model.Digital;
        entries.Children.Clear();
        evidence.Children.Clear();
        foreach (var (snapshot, digital) in Editions())
            if (snapshot.Links.Any(Useful)) AddEdition(snapshot, digital);
        if (shownCurrent is not null && entries.Children.Count == 0)
        {
            empty.Text = shownDigital is null ? "当前发行版未收录收听或购买入口。" : "本次未找到收听或购买入口。";
            entries.Children.Add(empty);
        }
        if (sources.IsExpanded) RenderEvidence();
        if (entries.Children.Count > 0) InteractionMotion.RevealContent(entries, .72f);
    }

    private IEnumerable<(MusicOutletSnapshot Snapshot, bool Digital)> Editions()
    {
        if (shownCurrent is not null) yield return (shownCurrent.Snapshot, false);
        if (shownDigital is null) yield break;
        foreach (var edition in shownDigital.Editions
            .OrderByDescending(x => x.Snapshot.Links.Any(l => l.Kind == MusicOutletKind.Listening)))
            yield return (edition.Snapshot, true);
    }

    private void RenderEvidence()
    {
        if (shownCurrent is null || evidence.Children.Count > 0) return;
        foreach (var (snapshot, digital) in Editions())
            AddEvidence(snapshot, digital ? "其他数字版" : "当前发行版");
        foreach (var note in new[] { shownCurrent.Warning, shownDigital?.Warning }.OfType<string>().Distinct())
            evidence.Children.Add(Text(12, note));
        if (shownDigital is not null)
            evidence.Children.Add(Text(12, "数字版入口属于同专辑组的其他发行物，曲目或母带可能不同；当前发行版保持不变。"));
    }

    private void AddEdition(MusicOutletSnapshot snapshot, bool digital)
    {
        var platforms = new StackPanel { Spacing = 6 };
        AddLinks(platforms, InDisplayOrder(snapshot).Where(x => Useful(x.Link)));
        if (shownDigital is null)
        {
            entries.Children.Add(platforms);
            return;
        }
        var label = digital ? string.Join(" · ", new[]
        {
            "数字版",
            snapshot.Date,
            snapshot.TrackCount is { } n ? $"{n} 首" : null
        }
            .Where(x => !string.IsNullOrWhiteSpace(x))) : "当前发行版";
        var text = Text(13, label);
        text.FontWeight = FontWeights.SemiBold;
        var metadata = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { text }
        };
        if (snapshot.Title != model?.Current?.Snapshot.Title)
            metadata.Children.Add(Text(13, snapshot.Title));
        if (snapshot.Artist != model?.Current?.Snapshot.Artist)
        {
            var performer = Text(12, snapshot.Artist);
            performer.Opacity = .75;
            metadata.Children.Add(performer);
        }
        var row = new Grid { ColumnSpacing = 16, RowSpacing = 6 };
        row.DefineColumns(new(216), ResponsiveGrid.Star);
        row.DefineRows(GridLength.Auto, GridLength.Auto);
        row.Children.Add(metadata);
        row.Children.Add(platforms);
        bool? wasNarrow = null;
        row.SizeChanged += (_, _) =>
        {
            var narrow = row.ActualWidth < 620;
            if (wasNarrow == narrow) return;
            wasNarrow = narrow;
            row.ColumnDefinitions[0].Width = narrow ? new(1, GridUnitType.Star) : new(216);
            row.ColumnDefinitions[1].Width = narrow ? new(0) : new(1, GridUnitType.Star);
            platforms.StackTrailing(narrow);
        };
        entries.Children.Add(row);
    }

    // The reader already verified and merged the release. Alias ties keep the original platform order.
    private static IEnumerable<(MusicOutletLink Link, string Name)> InDisplayOrder(MusicOutletSnapshot snapshot) =>
        snapshot.Links.Select(link => (Link: link, Name: PlatformName(link)))
            .OrderBy(x => x.Name, StringComparer.CurrentCulture).ThenBy(x => x.Link.Platform,
                StringComparer.CurrentCulture);

    private void AddLinks(StackPanel body, IEnumerable<(MusicOutletLink Link, string Name)> links)
    {
        foreach (var group in links.GroupBy(x => x.Link.Kind).OrderBy(x => x.Key))
        {
            var row = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
            var kind = group.Key switch
            {
                MusicOutletKind.Listening => "收听",
                MusicOutletKind.Purchase => "购买",
                _ => "资料"
            };
            var label = Text(12, kind);
            label.Opacity = .7;
            row.Children.Add(label);
            foreach (var (value, name) in group)
            {
                var content = Text(14, name);
                content.IsHitTestVisible = false;
                var link = new ExternalLinkButton { Content = content, MaxWidth = 260 };
                ToolTipService.SetToolTip(link, string.Join("\n", new[]
                {
                    MusicOutlets.PurposeLabel(value),
                    value.Regions.Length == 0 ? null : "地区 · " + string.Join(" / ", value.Regions),
                    value.Url
                }.OfType<string>()));
                AutomationProperties.SetAutomationId(link,
                    "MusicOutlet-" + value.Entity.Id + "-" + value.Kind + "-" + name);
                AutomationProperties.SetName(link, name + " · " + kind);
                link.Click += async (_, _) => await Open(value.Url);
                row.Children.Add(link);
            }
            body.Children.Add(row);
        }
    }

    private static string PlatformName(MusicOutletLink link) => new Uri(link.Url).Host switch
    {
        "www.amazon.co.jp" or "www.amazon.com" or "amazon.co.jp" or "amazon.com" => "Amazon",
        "www.discogs.com" or "discogs.com" => "Discogs",
        "vgmdb.net" or "www.vgmdb.net" => "VGMdb",
        "store.steampowered.com" => "Steam",
        _ => link.Platform
    };

    private void AddEvidence(MusicOutletSnapshot snapshot, string heading)
    {
        evidence.Children.Add(Text(13, heading + " · " + snapshot.Title));
        var links = InDisplayOrder(snapshot).ToArray();
        AddLinks(evidence, links.Where(x => !Useful(x.Link)));
        evidence.Children
            .Add(Text(12,
                $"{snapshot.Artist} · {snapshot.Date}\n{snapshot.Entity.Kind} · {snapshot.Entity.Id} · {snapshot.FetchedAtUtc:yyyy-MM-dd HH:mm} UTC"));
        foreach (var (value, name) in links)
        {
            foreach (var source in value.Sources)
                evidence.Children.Add(Text(12, name + " · " + source.Source + " · " + source.Note + "\n" + source.Url));
            foreach (var relation in value.Relationships)
                evidence.Children
                    .Add(Text(12,
                        $"{relation.Type} · {relation.Direction} · {relation.Entity.Kind}:{relation.Entity.Id}\n{relation.OriginalUrl}"));
        }
    }

    private void RenderSaved()
    {
        if (model?.Choices?.Items.Length is not > 0) return;
        saved.Children.Add(Text(13, "已保存的个人页面"));
        foreach (var choice in model.Choices.Items)
        {
            if (!MediaUserLinkRules.Valid(choice) || choice.Target.Provider != "iTunes" || !AppleAlbumCandidate
                .TryAlbumUrl(choice.Note, choice.Target.Resource[6..], out var id) || id != choice.Target.Id)
                continue;
            var row = new TagFlowPanel { HorizontalSpacing = 10, VerticalSpacing = 6 };
            var link = new ExternalLinkButton
            {
                Content = new TextBlock
                {
                    Text = choice.Title,
                    TextWrapping = TextWrapping.Wrap,
                    IsHitTestVisible = false
                }
            };
            ToolTipService.SetToolTip(link, "你保存的独立商店关联 · " + choice.Target.Resource[6..] + " · " + choice.Note);
            link.Click += async (_, _) => await Open(choice.Note);
            row.Children.Add(link);
            var remove = Button("移除");
            remove.Click += async (_, _) =>
                       {
                           var current = model;
                           var reference = current?.Reference;
                           if (current is null || dialog is not null) return;
                           dialog = this.Confirmation("移除这个商店关联？", "当前发行版和其他资料保持。", "移除");
                           try
                           {
                               if (await dialog.ShowInShellAsync() == ContentDialogResult.Primary &&
                                   ReferenceEquals(current, model) && current.Reference == reference)
                                   await current.RemoveAppleAsync(choice);
                           }
                           finally
                           {
                               dialog = null;
                           }
                       };
            row.Children.Add(remove);
            saved.Children.Add(row);
        }
    }

    private async Task Open(string url)
    {
        try
        {
            if (!MediaLinks.TryParse(url, out var uri) || !await Windows.System.Launcher.LaunchUriAsync(uri))
                throw new InvalidOperationException();
        }
        catch
        {
            status.Text = "暂时无法打开平台页面，请稍后重试。";
            status.Visibility = Visibility.Visible;
        }
    }

    private static Button Button(string value) => new()
    {
        Content = value,
        MinHeight = 32,
        CornerRadius = new(5),
        HorizontalAlignment = HorizontalAlignment.Left
    };

    internal object Evidence => new
    {
        reference = model?.Reference,
        expanded = section.IsExpanded,
        optionsExpanded = sources.IsExpanded,
        busy = model?.Busy,
        current = model?.Current,
        digital = model?.Digital,
        apple = model?.Apple,
        saved = model?.Choices?.Items,
        status = status.Text,
        statusVisible = status.Visibility == Visibility.Visible,
        sectionHeight = section.ActualHeight,
        contentRows = entries.Children.Count(x => x.Visibility == Visibility.Visible)
    };

    public void Cancel() => model?.Cancel();

    public void Deactivate()
    {
        dialog?.Hide();
        model?.SetContext(null);
        section.IsExpanded = false;
        Visibility = Visibility.Collapsed;
    }

    public void Dispose()
    {
        if (disposed) return;
        Deactivate();
        disposed = true;
        if (model is not null)
        {
            model.PropertyChanged -= Changed;
            model.Dispose();
        }
    }
}
