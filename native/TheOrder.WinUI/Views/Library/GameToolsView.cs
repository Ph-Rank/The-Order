using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls.Primitives;
using TheOrder.Domain;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using static TheOrder.WinUI.ShellDialog;

namespace TheOrder.WinUI.Views;

// One dialog owns its readers and the current version of the entry.
// Each tab retains its own controls and scroll position between visits.
internal sealed partial class GameToolsView : Grid, IDisposable
{
    private readonly MainWindow shell;
    private readonly OfflineLibraryClient library;
    private readonly MetadataSourceClient metadata;
    private readonly WindowsLocalResources resources;
    private readonly WindowsWalkthroughSessions companion;
    private readonly CancellationToken cancellation;
    private GameDetails details;

    private string GameId => details.Entry.Id;
    public TextBlock Notice { get; } = Label("");
    public bool OpenAssistantSettings { get; private set; }

    private readonly WalkthroughReaderView networkGuide;
    private readonly LocalDocumentReaderView localPreview, notePreview;
    private readonly StackPanel guides = Panel(), notes = Panel();
    private readonly TextBlock companionStatus = Label("");
    private readonly Button openSettings, openReading;
    private bool hasNotes;
    private readonly TagFlowPanel navigation = new() { HorizontalSpacing = 3, VerticalSpacing = 3 };
    private readonly Grid pages = new() { Margin = new Thickness(0, 16, 0, 0) };
    private readonly List<(string Key, FrameworkElement View, ToggleButton Button)> entries = [];
    private string? selected;

    public GameToolsView(MainWindow shell, GameDetails details, CancellationToken cancellation,
        OfflineLibraryClient library, MetadataSourceClient metadata, WindowsLocalResources resources,
        WindowsWalkthroughSessions companion, Func<long> authGeneration)
    {
        this.shell = shell;
        this.library = library;
        this.metadata = metadata;
        this.resources = resources;
        this.companion = companion;
        this.details = details;
        this.cancellation = cancellation;
        var work = details.Entry.Metadata?.Id;
        networkGuide = new(companion.Reader, work, authGeneration,
            () => library.CurrentSnapshot?.Find(GameId)?.Metadata?.Id == work);
        localPreview = LocalPreview(OverlayChannel.Local, "LocalGuideReader", guides);
        notePreview = LocalPreview(OverlayChannel.Notes, "LocalNotesReader", notes);
        openSettings = ActionButton("助手设置", () =>
        {
            OpenAssistantSettings = true;
            shell.ActiveDialog?.Hide();
            return Task.CompletedTask;
        }, "OpenGameAssistantSettings");
        openReading = ActionButton("打开攻略", () =>
        {
            Select(ReadingTab());
            return Task.CompletedTask;
        }, "OpenGameAssistantReading");

        Notice.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(Notice, AutomationLiveSetting.Polite);
        Notice.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            Notice.Visibility = string.IsNullOrWhiteSpace(Notice.Text) ? Visibility.Collapsed : Visibility.Visible);
        AutomationProperties.SetAutomationId(this, "GameToolsWorkspace");
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        Children.Add(new Border
        {
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SegmentTrack"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = navigation
        });
        SetRow(pages, 1);
        Children.Add(pages);
    }

    public async Task InitializeAsync(bool showAssistant)
    {
        AddPage("time", "\uE823", "游玩记录", TimePage());
        AddPage("network", "\uE128", "网络攻略", networkGuide, scroll: false);
        AddPage("overlay", "\uE8F2", "游戏内助手", AssistantPage());
        RefreshGuides();
        AddPage("local", "\uE8B7", "本地攻略", localPreview, scroll: false);
        await RefreshNotesAsync();
        AddPage("notes", "\uE8A5", "说明文件", notePreview, scroll: false);
        AddPage("metadata", "\uE8F1", "补充资料", MetadataPage());
        Select(showAssistant ? "overlay" : "network");
    }

    public void Dispose()
    {
        notePreview.Dispose();
        localPreview.Dispose();
        networkGuide.Dispose();
    }

    public Task PrepareReadingAsync() => networkGuide.PrepareAsync();

    private Button Command(string text, Func<Task> action, string? id = null)
        => ActionButton(text, () => shell.Dialogs.RunEditAsync(Notice, action, cancellation), id);

    private async Task Commit(Func<GameDetails, CancellationToken, Task<ClientResult>> action)
    {
        var result = await shell.ViewModel.ApplyLibraryChangeAsync(token => action(details, token),
            GameId, preserveSelection: true, cancellation: cancellation);
        Notice.Text = result.Message;
        if (!result.IsCommitted) return;
        details = await library.DetailsAsync(GameId, CancellationToken.None);
        if (cancellation.IsCancellationRequested) return;
        await RefreshTimeAsync();
        if (cancellation.IsCancellationRequested) return;
        RefreshGuides();
        RefreshLayers();
        await companion.RefreshLocalFilesAsync(GameId, cancellation);
    }

    private void AddPage(string key, string glyph, string label, FrameworkElement content, bool scroll = true)
    {
        FrameworkElement view = scroll ? new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0, 0, 0, 16)
        } : content;
        view.Visibility = Visibility.Collapsed;
        var button = new ToggleButton
        {
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SegmentItem"],
            Content = SymbolLabel(glyph, label),
            Padding = new Thickness(13, 5, 13, 5),
            MinHeight = 34,
            FontSize = 14
        };
        AutomationProperties.SetAutomationId(button, "GameToolsTab-" + key);
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => Select(key);
        navigation.Children.Add(button);
        entries.Add((key, view, button));
        pages.Children.Add(view);
        if (selected is null) Select(key);
    }

    private void Select(string key)
    {
        var next = entries.Single(e => e.Key == key);
        next.Button.IsChecked = true;
        if (selected == key) return;
        selected = key;
        foreach (var entry in entries)
        {
            bool active = entry.Key == key;
            entry.View.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (!active) entry.Button.IsChecked = false;
            if (!active && entry.View is LocalDocumentReaderView reader) reader.Remember();
        }
        if (IsLoaded) InteractionMotion.EnterPage(next.View);
        if (next.View is LocalDocumentReaderView current) LoadReader(current);
    }

    private static async void LoadReader(LocalDocumentReaderView reader) => await reader.EnsureReadingAsync();

    internal void SelectIndex(int index)
    {
        if (index < 0 || index >= entries.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        Select(entries[index].Key);
    }

    internal object Evidence => new
    {
        selected,
        width = ActualWidth,
        height = ActualHeight,
        navigationHeight = navigation.ActualHeight,
        contentHeight = pages.ActualHeight,
        directTabs = entries.Select(e => new
        {
            key = e.Key,
            visible = e.Button.Visibility == Visibility.Visible,
            width = e.Button.ActualWidth,
            height = e.Button.ActualHeight,
            selected = e.Button.IsChecked
        }).ToArray(),
        pages = entries.Select(e => new
        {
            key = e.Key,
            visible = e.View.Visibility == Visibility.Visible,
            width = e.View.ActualWidth,
            height = e.View.ActualHeight
        }).ToArray()
    };

    private readonly StackPanel layers = Panel();

    private StackPanel MetadataPage()
    {
        var provider = new SelectedFirstComboBox { Header = "资料源", OptionIndex = 0 };
        provider.Options.Add("Bangumi");
        provider.Options.Add("VNDB");
        var identifier = new TextBox
        {
            Header = "作品编号或作品链接",
            PlaceholderText = "输入所选站点的作品编号或网址",
            MaxLength = 500
        };
        var fill = new CheckBox { Content = "仅补全缺失字段", IsChecked = true };
        var fields = Panel();
        var previewText = Label("读取后可核对作品、章节与版本，再选择应用的字段。");
        (string Source, string Id, WorkMetadata Facts)? preview = null;
        string Source() => provider.OptionIndex == 0 ? "bangumi" : "vndb";
        bool Current(string source, string number) =>
            source == Source() && number == DirectMetadataIdentity.Normalize(source, identifier.Text);

        var apply = Command("确认应用所选字段", async () =>
        {
            if (preview is not { } item || !Current(item.Source, item.Id))
                throw new InvalidDataException("编号或资料源已变化，请重新读取预览。");
            var selection = fields.Children.OfType<CheckBox>().Where(x => x.IsChecked == true)
                .Select(x => (string)x.Tag).ToImmutableArray();
            if (selection.IsEmpty) throw new InvalidDataException("请选择要应用的字段。");
            await Commit((d, token) => metadata.ApplyAsync(d, item.Source, item.Id,
                item.Facts, selection, fill.IsChecked == true, token));
        }, "ApplyMetadataSource");
        apply.IsEnabled = false;
        var read = Command("读取预览", async () =>
        {
            apply.IsEnabled = false;
            preview = null;
            fields.Children.Clear();
            previewText.Text = "读取后可核对作品、章节与版本，再选择应用的字段。";
            var source = Source();
            var number = DirectMetadataIdentity.Normalize(source, identifier.Text);
            var fetched = await metadata.PreviewAsync(source, number,
                shell.Settings.Browsing.ShowNsfw, cancellation);
            if (cancellation.IsCancellationRequested || !Current(source, number)) return;
            preview = (source, number, fetched);
            string developers = string.Join(" / ", fetched.Developers);
            string released = fetched.ReleaseDate ?? "未知";
            previewText.Text = $"{fetched.Title}\n{fetched.OriginalTitle}\n发行 {released} · {developers}\n\n" +
                MediaFields.Prefix(fetched.Description, 1000);
            foreach (var field in MetadataMix.AvailableFields)
                fields.Children.Add(new CheckBox
                {
                    Content = FieldName(field),
                    Tag = field,
                    IsChecked = field != "cover" && field != "characters"
                });
            InteractionMotion.RevealContent(previewText, .72f);
            InteractionMotion.RevealContent(fields, .72f);
            apply.IsEnabled = true;
            Notice.Text = "请核对作品、章节与版本后应用。后应用的替换字段优先，可逐个撤回资料源。";
        }, "PreviewMetadataSource");
        RefreshLayers();
        identifier.VerticalAlignment = VerticalAlignment.Bottom;
        var lookup = ResponsiveGrid.FieldRow(provider, identifier, leadingWidth: 156);
        read.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        return Panel(
            DialogSection(DialogHeading("从其他站点补充资料"), lookup, read),
            DialogSection(DialogHeading("预览与字段选择"), previewText, fields, fill, apply),
            layers);
    }

    private void RefreshLayers()
    {
        layers.Children.Clear();
        foreach (var layer in details.Entry.MetadataMix?.Layers ?? [])
        {
            var fields = string.Join("、", layer.Fields.Select(FieldName));
            var label = Label($"{layer.Source} · {layer.SourceId} · {fields}");
            var remove = Command("撤回此资料源",
                () => Commit((game, token) => metadata.RemoveAsync(game, layer.Source, token)),
                "RemoveSource:" + layer.Source);
            layers.Children.Add(Panel(label, remove));
        }
    }

    private static string FieldName(string field) => field switch
    {
        "description" => "简介",
        "releaseDate" => "发行日期",
        "developers" => "制作公司",
        "tags" => "标签",
        "ratings" => "来源评分",
        "characters" => "角色",
        "cover" => "封面",
        _ => field
    };
}
