using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using TheOrder.Domain;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using static TheOrder.WinUI.ShellDialog;

namespace TheOrder.WinUI.Views;

internal sealed partial class GameToolsView
{
    private LocalDocumentReaderView LocalPreview(int channel, string automationId, StackPanel management)
    {
        var view = new LocalDocumentReaderView(companion, GameId, channel);
        AutomationProperties.SetAutomationId(view, automationId);
        view.SetFileManagement(management);
        return view;
    }

    private Task<string?> PickReadingFile()
    {
        var current = shell.Sessions.Session?.Session?.Native;
        var installation = current?.GameId == GameId && current.Lifecycle == SessionLifecycle.Open
            ? current.InstallationId
            : null;
        var folder = LocalReadingPickerFolder.Select(details.Entry, installation, Directory.Exists);
        return shell.PickFileInFolder(folder, LocalDocuments.Extensions.ToArray());
    }

    private string ReadingTab()
    {
        bool networkReady = !networkGuide.Model.Items.IsEmpty;
        if (!details.Entry.GuidePaths.IsEmpty && (companion.SourceFor(GameId) == OverlayChannel.Local || !networkReady))
            return "local";
        if (hasNotes && !networkReady) return "notes";
        return networkGuide.Model.WorkId is not null ? "network" : "local";
    }

    public void RefreshAssistant()
    {
        var current = companion.NoticeFor(GameId);
        string message = !companion.CanConfigure ? companion.Message : !companion.Enabled ? "游戏内助手已关闭。"
            : current?.Message ?? "从书架启动游戏后，可在这里查看助手状态。";
        if (companionStatus.Text != message) companionStatus.Text = message;
        openSettings.Content = current?.Action == GuideLaunchAction.ChangeShortcut ? "更改快捷键" : "助手设置";
        openReading.Visibility = current?.Action == GuideLaunchAction.OpenReading
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (openReading.Visibility == Visibility.Visible)
            openReading.Content = ReadingTab() == "notes" ? "打开说明文件" : "打开攻略";
    }

    private StackPanel AssistantPage()
    {
        var source = new SelectedFirstComboBox
        {
            Header = "本作品的攻略来源",
            OptionIndex = companion.SourceFor(GameId),
            IsEnabled = companion.CanConfigure
        };
        source.Options.Add("网络攻略（默认）");
        source.Options.Add("本地攻略");
        AutomationProperties.SetAutomationId(companionStatus, "GameAssistantSessionStatus");
        AutomationProperties.SetLiveSetting(companionStatus, AutomationLiveSetting.Polite);
        var saveSource = ActionButton("保存攻略来源", async () =>
        {
            source.IsEnabled = false;
            try
            {
                await companion.ConfigureSourceAsync(GameId, source.OptionIndex);
                Notice.Text = "已保存攻略来源。";
            }
            catch
            {
                Notice.Text = "攻略来源未能保存，请重试。";
            }
            finally
            {
                source.IsEnabled = companion.CanConfigure;
            }
        }, "SaveGuideSource", () => companion.CanConfigure);
        var companionActions = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        companionActions.Children.Add(openReading);
        companionActions.Children.Add(openSettings);
        ToolTipService.SetToolTip(source, "没有网络攻略时会自动使用本地攻略。");
        var statusHeading = DialogHeading("本次助手状态");
        AutomationProperties.SetHeadingLevel(statusHeading, AutomationHeadingLevel.Level2);
        var state = new Grid { ColumnSpacing = 18 };
        state.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        state.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        state.Children.Add(new Border
        {
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["GlyphTile"],
            Child = new FontIcon
            {
                Glyph = "\uE8F2",
                Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SectionGlyph"]
            }
        });
        var summary = Panel(statusHeading, companionStatus, companionActions);
        SetColumn(summary, 1);
        state.Children.Add(summary);
        source.Header = null;
        AutomationProperties.SetName(source, "本作品的攻略来源");
        source.MinWidth = 192;
        var options = new TagFlowPanel { HorizontalSpacing = 12, VerticalSpacing = 8 };
        options.Children.Add(source);
        options.Children.Add(saveSource);
        return Panel(DialogSection(state), DialogSection(DialogHeading("本作品的攻略来源"),
            Label("没有网络攻略时会自动使用本地攻略。"), options));
    }

    private async Task SaveGuideAsync(string? previous = null)
    {
        if (await PickReadingFile() is not { } path)
        {
            Notice.Text = previous is null ? "已取消选择。" : "已取消，攻略文件未更换。";
            return;
        }
        await resources.ValidateGuideAsync(path, cancellation);
        await Commit((d, token) => previous is null
            ? library.SaveGuideAsync(d, path, token)
            : library.ReplaceGuideAsync(d, previous, path, token));
    }

    private void RefreshGuides()
    {
        guides.Children.Clear();
        guides.Children.Add(Command("添加攻略文件", () => SaveGuideAsync(), "AddLocalGuide"));
        var files = details.Entry.GuidePaths
            .Select(path => new LocalReadingFile(path, Path.GetFileName(path), "guide")).ToImmutableArray();
        var manage = Panel();
        foreach (var file in files)
        {
            var path = file.Path;
            var actions = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
            actions.Children.Add(Command("在程序内阅读", () => localPreview.SetFilesAsync(files, path)));
            actions.Children.Add(Command("用系统程序打开", async () =>
            {
                await resources.OpenGuideAsync(path);
                Notice.Text = "已交给系统默认程序打开。";
            }));
            actions.Children.Add(Command("更换攻略文件", () => SaveGuideAsync(path)));
            actions.Children.Add(Command("移除攻略链接", () =>
                Commit((d, token) => library.SaveGuideAsync(d, null, token, path))));
            var label = Label(file.Name, 15);
            ToolTipService.SetToolTip(label, path);
            manage.Children.Add(Panel(label, actions, new SmoothExpander
            {
                Header = "文件位置",
                Content = Label(path),
                HorizontalAlignment = HorizontalAlignment.Stretch
            }));
        }
        if (!files.IsEmpty) guides.Children.Add(manage);
        _ = localPreview.SetFilesAsync(files, load: selected == "local");
    }

    private async Task RefreshNotesAsync()
    {
        var files = companion.LocalFiles(GameId).Notes;
        if (cancellation.IsCancellationRequested) return;
        var paths = files.Select(f => f.Path);
        async Task SaveAsync(IEnumerable<string> revised)
        {
            await companion.ConfigureNotesAsync(GameId, revised);
            await RefreshNotesAsync();
        }

        hasNotes = !files.IsEmpty;
        notes.Children.Clear();
        notes.Children.Add(Command("添加说明／注释文件", async () =>
        {
            if (await PickReadingFile() is not { } path) return;
            await resources.ValidateGuideAsync(path, cancellation);
            await SaveAsync(paths.Append(path));
        }, "AddLocalNote"));
        var manage = Panel();
        foreach (var file in files)
            manage.Children
                .Add(Panel(Label(file.Name), Command("移除说明链接", () => SaveAsync(paths.Where(p => p != file.Path)))));
        if (hasNotes) notes.Children.Add(manage);
        await notePreview.SetFilesAsync(files, load: selected == "notes");
    }
}
