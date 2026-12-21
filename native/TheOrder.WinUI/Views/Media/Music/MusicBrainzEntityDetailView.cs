using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using TheOrder.Presentation;

using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

// A bounded, read-only branch of the album navigation. The album stays mounted
// at its original offset; returning through this branch never rematches it.
public sealed class MusicBrainzEntityDetailView : Grid, IDisposable
{
    private const int MaximumHistory = 16;

    private sealed record Frame(MusicBrainzEntityResult Result, double Offset, bool Aliases,
        bool Relations, bool Evidence);

    private readonly List<Frame> history = [];
    private readonly TextBlock type = Text(13), title = Text(28), subtitle = Text(14), message = Text(14),
        original = Text(13);
    private readonly TagFlowPanel facts = MusicDetailFormatting.Facts();
    private readonly MusicListeningView listening;
    private readonly CreditColumnsPanel links = new();
    private readonly Expander aliases = Expand("其他名称"), relations = Expand("专业关系"), evidence = Expand("资料来源与关系依据");
    private readonly StackPanel evidenceBody = new() { Spacing = 8 };
    private readonly Button back = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly FontIcon symbol = new();
    private readonly ExternalLinkButton external = new() { Content = "MusicBrainz 原资料" };
    private readonly Button refresh = new() { Content = "刷新资料" }, retry = new() { Content = "重试" },
        cancel = new() { Content = "取消读取" };
    private readonly LoadingMark progress = new() { Width = 20, Height = 20 };
    private readonly ScrollViewer scroll;
    private readonly DetailPosition position;
    private readonly MusicBrainzEntityViewModel model;
    private MusicBrainzEntityDetail? shown;
    private bool active, disposed;
    private readonly Action returnToAlbum;

    internal MusicBrainzEntityDetailView(IMusicBrainzEntityReader reader, IMusicListeningReader? outlets,
        Action returnToAlbum)
    {
        this.returnToAlbum = returnToAlbum;
        listening = new(outlets);
        model = new(reader);
        model.PropertyChanged += Changed;
        AutomationProperties.SetAutomationId(this, "MusicEntityDetail");
        AutomationProperties.SetAutomationId(title, "MusicEntityTitle");
        AutomationProperties.SetAutomationId(back, "MusicEntityBack");
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var styles = Microsoft.UI.Xaml.Application.Current.Resources;
        back.Style = (Style)styles["CommandButtonStyle"];
        symbol.Style = (Style)styles["SectionGlyph"];
        type.Style = (Style)styles["MediaTypeStyle"];
        subtitle.Style = (Style)styles["SecondaryTextStyle"];
        var labels = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center,
            Children = { type, title, subtitle } };
        var header = new Grid { ColumnSpacing = 18 };
        header.DefineColumns(GridLength.Auto, ResponsiveGrid.Star);
        Grid.SetColumn(labels, 1);
        header.Children.Add(new Border { Style = (Style)styles["GlyphTile"], Width = 64, Height = 64, Child = symbol });
        header.Children.Add(labels);
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        var actions = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8, CenterInlineItems = false };
        actions.Children.Add(progress);
        actions.Children.Add(cancel);
        actions.Children.Add(retry);
        actions.Children.Add(refresh);
        aliases.Content = original;
        relations.Content = links;
        relations.IsExpanded = true;
        evidence.Content = evidenceBody;
        var body = new StackPanel
        {
            Spacing = 16,
            MaxWidth = 1160,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children =
            {
                back, ShellDialog.DialogSection(header), message, actions, listening, facts,
                aliases, relations, external, evidence
            }
        };
        scroll = DetailScroll(body);
        position = new(scroll);
        Children.Add(scroll);
        back.Click += (_, _) => GoBack();
        cancel.Click += (_, _) => model.Cancel();
        retry.Click += async (_, _) => await model.RefreshAsync();
        refresh.Click += async (_, _) => await model.RefreshAsync();
        external.Click += async (_, _) =>
        {
            var reference = model.Item;
            var requestVersion = model.Version;
            if (reference is null || !active || disposed) return;
            try
            {
                await ExternalLinkButton.OpenMusicBrainzAsync(reference.Url);
            }
            catch
            {
                if (active && !disposed && model.Version == requestVersion) ShowMessage("未能打开原资料，请稍后重试。");
            }
        };
        SizeChanged += (_, _) => title.FontSize = ActualWidth < 520 ? 24 : 28;
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Deactivate();
        };

    }

    public async Task OpenAsync(MusicBrainzReference reference)
    {
        if (disposed) return;
        history.Clear();
        active = true;
        shown = null;
        ResetSections();
        position.Restore(0);
        InteractionMotion.EnterPage(scroll);
        await model.OpenAsync(reference);
    }

    private async Task FollowAsync(MusicBrainzReference reference)
    {
        if (!active || disposed || model.IsBusy || model.Result is not { } result) return;
        if (reference == result.Detail.Reference) return;
        if (history.Count == MaximumHistory)
        {
            ShowMessage("已到达本次浏览深度，请返回上一项后继续探索。");
            return;
        }
        history.Add(new(result, scroll.VerticalOffset, aliases.IsExpanded, relations.IsExpanded, evidence.IsExpanded));
        shown = null;
        ResetSections();
        position.Restore(0);
        InteractionMotion.EnterPage(scroll);
        await model.OpenAsync(reference);
    }

    public bool GoBack()
    {
        if (!active || disposed) return false;
        if (history.Count == 0)
        {
            Deactivate();
            returnToAlbum();
            return true;
        }
        var previous = history[^1];
        history.RemoveAt(history.Count - 1);
        shown = null;
        model.Restore(previous.Result);
        aliases.IsExpanded = previous.Aliases;
        relations.IsExpanded = previous.Relations;
        evidence.IsExpanded = previous.Evidence;
        position.Restore(previous.Offset);
        return true;
    }

    private void Changed(object? sender, PropertyChangedEventArgs args)
    {
        if (active && !disposed) Render();
    }

    private void Render()
    {
        var detail = model.Detail;
        listening.SetContext(detail?.Reference.Kind == MusicBrainzEntityKind.Recording ? detail.Reference : null);
        symbol.Glyph = model.Item?.Kind switch
        {
            MusicBrainzEntityKind.Artist => "\uE716",
            MusicBrainzEntityKind.Recording => "\uE720",
            _ => "\uE8D6"
        };
        type.Text = Kind(model.Item?.Kind);
        title.Text = detail?.Title ?? (model.IsBusy ? "正在读取资料…" : "音乐资料");
        subtitle.Text = string.Join(" · ", new[]
        {
            MusicDetailFormatting.EntityType(detail?.EntityType),
            detail?.Disambiguation
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        subtitle.Visibility = VisibilityFor.When(subtitle.Text.Length > 0);
        ShowMessage(model.Message);
        var backLabel = history.Count == 0 ? "返回专辑" : "返回上一项";
        if (AutomationProperties.GetName(back) != backLabel)
        {
            back.Content = ShellDialog.SymbolLabel("\uE72B", backLabel);
            AutomationProperties.SetName(back, backLabel);
        }
        progress.IsActive = model.IsBusy;
        progress.Visibility = VisibilityFor.When(progress.IsActive);
        cancel.Visibility = VisibilityFor.When(progress.IsActive);
        retry.Visibility = VisibilityFor.When(model.State is MetadataState.Failed or MetadataState.Cancelled);
        refresh.IsEnabled = retry.IsEnabled = model.CanLoad;
        external.IsEnabled = model.Item is not null;
        // A null detail must always clear the old entity while loading or after
        // a permanent failure, even when navigation reset the render sentinel.
        if (detail is not null && ReferenceEquals(shown, detail)) return;
        shown = detail;
        facts.Children.Clear();
        links.Children.Clear();
        evidenceBody.Children.Clear();
        aliases.Visibility = VisibilityFor.When(detail?.Aliases.Length > 0);
        original.Text = string.Join("\n", detail?.Aliases ?? []);
        relations.Visibility = VisibilityFor.When(detail?.Relations.Length > 0);
        if (detail is null) return;
        InteractionMotion.EnterPage(scroll);
        foreach (var fact in detail.Facts)
        {
            if (fact.Label == "艺术家" && detail.ArtistCredits.Length > 0)
            {
                var label = Text(12, "艺术家");
                label.Opacity = .72;
                facts.Children.Add(new StackPanel
                {
                    Spacing = 3,
                    Children = { label, MusicDetailFormatting.Artists(detail.ArtistCredits, FollowAsync) }
                });
                continue;
            }
            var value = fact.Label == "语言"
                ? string.Join(" / ", fact.Value.Split(" · ").Select(MusicDetailFormatting.Language))
                : fact.Value;
            facts.Children.Add(MusicDetailFormatting.Fact(fact.Label, value));
        }
        relations.Header = "专业关系 · " + detail.Relations.Length;
        foreach (var relation in detail.Relations)
        {
            var target = relation.Target;
            var content = new StackPanel { Spacing = 4, IsHitTestVisible = false };
            var role = Text(12, RelationLabel(detail.Reference.Kind, relation));
            role.Opacity = .75;
            content.Children.Add(role);
            var name = Text(15, relation.Title);
            name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            content.Children.Add(name);
            var note = string.Join(" · ", new[] { Kind(target.Kind), relation.Attributes.Length > 0
                ? string.Join(" / ", relation.Attributes.Select(MusicDetailFormatting.Attribute))
                : null,
                relation.Begin, relation.End }.Where(x => !string.IsNullOrWhiteSpace(x)));
            var noteText = Text(12, note);
            noteText.Opacity = .7;
            content.Children.Add(noteText);
            var button = new Button
            {
                Content = content,
                Padding = new(12, 10, 12, 10),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                CornerRadius = new(8)
            };
            AutomationProperties.SetName(button, relation.Title + " · " + Kind(target.Kind));
            button.Click += async (_, _) => await FollowAsync(target);
            links.Children.Add(button);
            evidenceBody.Children.Add(Text(12,
                relation.RelationType + " · " + relation.Direction + " · " + relation.Title + "\n" + target.Url));
        }
        if (detail.RelationsTruncated) links.Children.Add(Text(13, "本次仅显示部分关系；更多资料可在原站查看。"));
        evidenceBody.Children.Insert(0,
            Text(13, "来源 · MusicBrainz\n" + detail.Reference.Kind + " · " + detail.Reference.Id));
        if (detail.Relations.Length == 0 && !detail.ArtistCredits.Any(x => x.ArtistId is not null))
            facts.Children.Add(Text(13, "此条目暂未提供可继续浏览的关系。"));
    }

    private static string RelationLabel(MusicBrainzEntityKind from, MusicBrainzEntityRelation relation) =>
        relation.RelationType switch
        {
            "composer" => from == MusicBrainzEntityKind.Artist ? "作曲作品" : "作曲",
            "lyricist" => from == MusicBrainzEntityKind.Artist ? "作词作品" : "作词",
            "arranger" => "编曲",
            "performance" => relation.Target.Kind == MusicBrainzEntityKind.Work ? "对应作品" : "相关录音",
            "vocal" => "演唱",
            "instrument" => "演奏",
            "producer" => "制作",
            "member of band" => "成员关系",
            "parts" => "组成关系",
            "based on" => "改编关系",
            _ => relation.RelationType
        };

    private static string Kind(MusicBrainzEntityKind? kind) => kind switch
    {
        MusicBrainzEntityKind.Recording => "录音",
        MusicBrainzEntityKind.Work => "音乐作品",
        MusicBrainzEntityKind.Artist => "音乐人 / 团体",
        _ => "音乐资料"
    };

    private void ResetSections()
    {
        aliases.IsExpanded = evidence.IsExpanded = false;
        relations.IsExpanded = true;
    }

    private void ShowMessage(string value)
    {
        message.Text = value;
        message.Visibility = VisibilityFor.When(value.Length > 0);
    }

    internal Task FollowForFixture(MusicBrainzReference reference) => FollowAsync(reference);
    internal void Cancel() => model.Cancel();
    internal Task RefreshAsync() => model.RefreshAsync();

    internal object Evidence => new
    {
        active,
        state = model.State.ToString(),
        reference = model.Item,
        title = title.Text,
        historyDepth = history.Count,
        fromCache = model.Result?.FromCache,
        stale = model.Result?.IsStale,
        facts = model.Detail?.Facts,
        relations = model.Detail?.Relations,
        artistCredits = model.Detail?.ArtistCredits,
        listening = listening.Evidence,
        artistLinks = facts.Children.OfType<StackPanel>().SelectMany(x => x.Children.OfType<TagFlowPanel>())
            .SelectMany(x => x.Children.OfType<HyperlinkButton>()).Select(InteractiveCardEvidence.Hit).ToArray(),
        visualFactCount = facts.Children.Count,
        visualRelationCount = links.Children.OfType<Button>().Count(),
        message = message.Text,
        scrollOffset = scroll.VerticalOffset,
        width = ActualWidth,
        links = links.Children.OfType<Button>().Select(InteractiveCardEvidence.Hit).ToArray()
    };

    public void Deactivate()
    {
        InteractionMotion.StopPage(scroll);
        position.Cancel();
        active = false;
        model.Deactivate();
        listening.Deactivate();
        progress.IsActive = false;
        history.Clear();
        shown = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        Deactivate();
        disposed = true;
        model.PropertyChanged -= Changed;
        model.Dispose();
        listening.Dispose();
    }
}
