using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;
using static TheOrder.WinUI.ShellDialog;
using static TheOrder.WinUI.FixtureControls;

namespace TheOrder.WinUI;

internal sealed class LibraryFixture(MainWindow shell, ContentControl contentHost, FilesViewModel files,
    RecognitionViewModel recognition, CatalogViews catalog, FixtureFiles output)
{
    private Task pendingDialog = Task.CompletedTask;

    // Extends the pre-existing bounded Test fixture. No arbitrary paths, processes,
    // authentication, or production commands are accepted by these actions.
    internal async Task RunAsync(JsonElement request, string action)
    {
        if (!output.Active || Program.Profile is not { } profile)
            throw new InvalidOperationException();
        if (action == "p1Close")
        {
            shell.ActiveDialog?.Hide();
            await pendingDialog;
            return;
        }

        if (action == "p1ContextClose")
            shell.LibraryView.CloseCardMenuFixture();
        else if (action == "p1CancelInstallation")
            files.CancelDraft();
        else
            await (action switch
            {
                "p1PagesInspect" => InspectPagesAsync(request, profile.Root),
                "p1DetailsInspect" => InspectDetailsAsync(request),
                "p1ContextMenu" or "p1LaunchSettings" or "p1Recognize" => RunCardFixtureAsync(request, action),
                "p1DismissDiscovery" => shell.Folders.IgnoreStatusDiscoveryAsync(),
                "p1ReviewDiscovery" => shell.Folders.ReviewDiscoveredGamesAsync(),
                "p1ContextInvoke" => InvokeCardCommandFixtureAsync(request),
                "p1IgnoreCandidate" => IgnoreCandidateFixtureAsync(request),
                "p1SourceToggle" => ToggleSourceFixtureAsync(request),
                "p1Installation" => OpenInstallationFixtureAsync(request),
                "p1ImportSelect" => SelectImportFixtureAsync(request),
                "p1ImportInvoke" => InvokeImportFixtureAsync(request),
                "p1ScrollInstallation" => ScrollInstallationFixtureAsync(request),
                "p1Dialog" => OpenDialogFixtureAsync(request),
                "p1Tab" => SelectTabFixtureAsync(request),
                "p1Shortcut" => RecordShortcutFixtureAsync(request),
                "p1LocalView" => ReadLocalFixtureAsync(request),
                "p1GuideView" => ReadGuideFixtureAsync(request, output.Directory),
                "p1Statistics" => SelectStatisticsFixtureAsync(request),
                "p1Fill" => FillDialogFixtureAsync(request),
                "p1Invoke" => InvokeButtonFixtureAsync(request),
                "p1Capture" or "p1Evidence" => Task.CompletedTask,
                _ => throw new InvalidDataException("Unsupported visual fixture action.")
            });

        var view = CurrentFixtureView();
        await WriteEvidenceAsync(view);
        if (action == "p1Capture") await output.CaptureAsync(view, request.GetProperty("value").GetString() ?? "");
    }

    private async Task RunCardFixtureAsync(JsonElement request, string action)
    {
        var id = request.GetProperty("id").GetString() ?? throw new InvalidDataException();
        if (shell.CurrentLibrary?.Find(id) is null || shell.ActiveDialog is not null)
            throw new InvalidDataException();

        if (action == "p1LaunchSettings")
        {
            await shell.Games.OpenLaunchSettingsAsync(id);
            return;
        }

        await shell.Navigate(WorkspacePage.Library);
        if (action == "p1ContextMenu")
        {
            await shell.LibraryView.ShowCardMenuFixtureAsync(id);
            return;
        }

        recognition.UseOnline = false;
        recognition.IncludePe = false;
        await recognition.StartAsync([id], RecognitionMode.Reidentify);
    }

    private async Task InvokeCardCommandFixtureAsync(JsonElement request)
    {
        var text = request.GetProperty("value").GetString();
        if (text is not ("打开详情" or "编辑" or "选择" or "启动设置" or "启动设置（LE / Magpie）"))
            throw new InvalidDataException();
        var item = shell.LibraryView.ContextItemFixture(text == "启动设置（LE / Magpie）" ? UiText.Get("启动设置") : text);
        if (!item.IsEnabled) throw new InvalidOperationException();
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(item) ??
            new MenuFlyoutItemAutomationPeer(item);
        if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            throw new InvalidOperationException();
        invoke.Invoke();
        await Task.Delay(600);
    }

    private async Task IgnoreCandidateFixtureAsync(JsonElement request)
    {
        if (!files.IsSourceDiscovery) throw new InvalidDataException();
        var index = request.GetProperty("value").GetInt32();
        if (index < 0 || index >= files.Candidates.Count) throw new InvalidDataException();
        await shell.Folders.IgnoreDiscoveredAsync([files.Candidates[index]]);
    }

    private async Task ToggleSourceFixtureAsync(JsonElement request)
    {
        var toggle = FixtureElements<ToggleSwitch>(shell.ActiveDialog).Single(t =>
            AutomationProperties.GetAutomationId(t).StartsWith("ShowUnconfirmedSteam:", StringComparison.Ordinal));
        toggle.IsOn = request.GetProperty("value").GetBoolean();
        await Task.Delay(100);
        await shell.Dialogs.PendingEdit;
    }

    private async Task OpenInstallationFixtureAsync(JsonElement request)
    {
        var id = request.GetProperty("id").GetString() ?? throw new InvalidDataException();
        if (shell.CurrentLibrary?.Find(id) is null) throw new InvalidDataException();
        await shell.Games.Installations.OpenAsync(id, shell.ResolveUnsavedAsync,
            () => shell.Navigate(WorkspacePage.Installations));
        files.Edit(files.Installations!.Rows
            .Single(r => r.Installation.Id == request.GetProperty("value").GetString()));
        await Task.Delay(200);
    }

    private ImportPage RequireImportPage()
    {
        if (shell.ViewModel.Page != WorkspacePage.Import || shell.ActiveDialog is not null)
            throw new InvalidOperationException();
        return shell.ImportView;
    }

    private Task SelectImportFixtureAsync(JsonElement request)
    {
        var list = FixtureControl<ListView>(RequireImportPage(), "ScanCandidates");
        var index = request.GetProperty("value").GetInt32();
        if (index < 0 || index >= files.Candidates.Count || !files.Candidates[index].Preflight.CanAttach)
            throw new InvalidDataException();
        list.SelectedItems.Add(files.Candidates[index]);
        return Task.CompletedTask;
    }

    private async Task InvokeImportFixtureAsync(JsonElement request)
    {
        var page = RequireImportPage();
        var id = request.GetProperty("value").GetString();
        if (id is not ("SelectAllImportGames" or "ClearImportSelection" or "IgnoreSelectedCandidates" or
            "IgnoreAllCandidates" or "ViewImportedLibrary"))
            throw new InvalidDataException();
        var button = FixtureControl<Button>(page, id);
        VisualTree.Invoke(button);
        await Task.Delay(250);
    }

    private async Task ScrollInstallationFixtureAsync(JsonElement request)
    {
        if (files.Draft is null || shell.ActiveDialog is not null) throw new InvalidOperationException();
        var id = request.GetProperty("value").GetString();
        if (id is not ("SaveFolderPath" or "SaveInstallation" or "LaunchHelpers"))
            throw new InvalidDataException();
        shell.InstallationsPage.ExpandSectionForEvidence(id!);
        var viewElements = FixtureElements<FrameworkElement>(shell.InstallationsPage).ToArray();
        var target = viewElements.Single(e => AutomationProperties.GetAutomationId(e) == id);
        var scroll = viewElements.OfType<ScrollViewer>().Single(s => s.Content is StackPanel);
        var point = target.TransformToVisual((UIElement)scroll.Content)
            .TransformPoint(new Windows.Foundation.Point());
        scroll.ChangeView(null, Math.Max(0, point.Y - 12), null, true);
        await Task.Delay(200);
    }

    private async Task OpenDialogFixtureAsync(JsonElement request)
    {
        if (shell.ActiveDialog is not null || !pendingDialog.IsCompleted)
            throw new InvalidOperationException("Dialog already open.");
        var id = request.TryGetProperty("id", out var key) ? key.GetString() : null;
        pendingDialog = request.GetProperty("value").GetString() switch
        {
            "sources" => shell.Folders.OpenSourcesAsync(),
            "statistics" => OpenStatisticsAsync(id),
            "game" when id is not null && shell.CurrentLibrary?.Find(id) is not null => shell.Dialogs.OpenGameToolsAsync(id),
            _ => throw new InvalidDataException("Unknown bounded P1 view.")
        };
        for (int i = 0; i < 50 && shell.ActiveDialog?.IsLoaded != true; i++)
        {
            if (pendingDialog.IsCompleted)
            {
                await pendingDialog;
                break;
            }
            await Task.Delay(100);
        }
        if (shell.ActiveDialog?.IsLoaded != true)
            throw new InvalidOperationException("Dialog failed to load.");
    }

    private async Task SelectTabFixtureAsync(JsonElement request)
    {
        var index = request.GetProperty("value").GetInt32();
        if (FixtureElements<GameToolsView>(shell.ActiveDialog).SingleOrDefault() is { } tools)
            tools.SelectIndex(index);
        else
        {
            var pivot = FixtureElements<Pivot>(shell.ActiveDialog).Single();
            if (index < 0 || index >= pivot.Items.Count) throw new InvalidDataException();
            pivot.SelectedIndex = index;
        }
        await Task.Delay(350);
    }

    private async Task RecordShortcutFixtureAsync(JsonElement request)
    {
        if (shell.ViewModel.Page != WorkspacePage.Settings || shell.ActiveDialog is not null)
            throw new InvalidOperationException("Shortcut fixture requires the game assistant settings.");
        var input = shell.SettingsView.GuideShortcut ??
            throw new InvalidOperationException("Game assistant settings are not open.");
        var value = request.GetProperty("value").GetString();
        if (value == "record")
        {
            int key = request.GetProperty("key").GetInt32(),
                modifiers = request.GetProperty("modifiers").GetInt32();
            if (key is not (0x4a or 0x4b or 0x77 or 0x20) || modifiers is < 0 or > 7)
                throw new InvalidDataException("Bounded synthetic shortcut required");
            input.BeginRecording();
            await input.RecordAsync(key, modifiers);
        }
        else if (value == "capture")
            input.BeginRecording();
        else if (value != "evidence") throw new InvalidDataException();
        await output.AppendAsync("shortcut-evidence.jsonl", input.Evidence);
    }

    private async Task ReadLocalFixtureAsync(JsonElement request)
    {
        string channel = request.GetProperty("channel").GetString() ?? "";
        if (channel is not ("guide" or "notes")) throw new InvalidDataException();
        var local = FixtureElements<Views.LocalDocumentReaderView>(shell.ActiveDialog)
            .Single(x => AutomationProperties.GetAutomationId(x) == (channel == "guide"
            ? "LocalGuideReader"
            : "LocalNotesReader"));
        switch (request.GetProperty("value").GetString())
        {
            case "page":
                await local.PageForTestAsync(request.GetProperty("index").GetInt32());
                break;
            case "file":
                await local.FileForTestAsync(request.GetProperty("index").GetInt32());
                break;
            case "scroll":
                local.ScrollForTest((float)request.GetProperty("progress").GetDouble());
                break;
            case "remember":
                local.Remember();
                break;
            default: throw new InvalidDataException();
        }
        await Task.Delay(150);
    }

    private async Task ReadGuideFixtureAsync(JsonElement request, string directory)
    {
        var reader = FixtureElements<Views.WalkthroughReaderView>(shell.ActiveDialog).Single();
        switch (request.GetProperty("value").GetString())
        {
            case "graph":
                reader.SetGraphForFixture(true);
                break;
            case "body":
                reader.SetGraphForFixture(false);
                break;
            case "original":
                reader.SetOriginalForFixture(request.GetProperty("enabled").GetBoolean());
                break;
            case "end":
                await reader.EndForFixtureAsync();
                break;
            case "flowProbe":
                await reader.ProbeGraphForFixtureAsync();
                break;
            case "flowPicker":
                await reader.ProbeGraphForFixtureAsync("picker", request.GetProperty("id").GetString());
                break;
            case "flowInspect":
            case "flowRead":
            case "flowFilter":
            case "flowCollections":
            case "flowFit":
                await reader.ProbeGraphForFixtureAsync(request.GetProperty("value").GetString() switch
                {
                    "flowRead" => "read",
                    "flowFilter" => "filter",
                    "flowCollections" => "collections",
                    "flowFit" => "fit",
                    _ => "inspect"
                }, request.GetProperty("id").GetString());
                break;
            case "flowCapture":
                string graphCaptureName = request.GetProperty("id").GetString() ?? "";
                if (graphCaptureName.Length is < 1 or > 70 ||
                    graphCaptureName.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                    throw new InvalidDataException();
                await reader.CaptureGraphForFixtureAsync(Path.Combine(directory, graphCaptureName + ".png"));
                break;
            case "route":
                int index = request.GetProperty("index").GetInt32();
                var document = reader.Model.Document ?? throw new InvalidOperationException();
                if (index < 0 || index >= document.Segments.Length) throw new InvalidDataException();
                reader.SetGraphForFixture(true);
                reader.InvokeRouteForFixture(document.Segments[index].Key);
                break;
            default: throw new InvalidDataException();
        }
        await Task.Delay(200);
    }

    private async Task SelectStatisticsFixtureAsync(JsonElement request)
    {
        if (shell.ActiveDialog?.Title as string != "游玩统计") throw new InvalidDataException();
        var combos = FixtureElements<SelectedFirstComboBox>(shell.ActiveDialog).ToArray();
        var index = request.GetProperty("value").GetInt32();
        if (index is < 0 or > 1) throw new InvalidDataException();
        combos.Single(c => c.Header as string == "统计区间").OptionIndex = index;
        if (request.TryGetProperty("id", out var id))
        {
            var choose = combos.Single(c => c.Header as string == "作品");
            var selected = id.GetString();
            choose.SelectedOption = choose.PrimaryOptions.OfType<StatisticsGameOption>()
                .Single(option => option.Id == selected);
            if (choose.SelectedOption is not StatisticsGameOption current || current.Id != selected)
                throw new InvalidOperationException("Wrong statistics filter selected.");
        }
        await Task.Delay(200);
    }

    private async Task FillDialogFixtureAsync(JsonElement request)
    {
        if (request.GetProperty("value").GetString() == "manual"
            && FixtureElements<Expander>(shell.ActiveDialog).SingleOrDefault(x =>
                AutomationProperties.GetAutomationId(x) == "ManualPlaytimeEditor") is { } correction)
        {
            correction.IsExpanded = true;
            await Task.Delay(400);
        }
        var controls = FixtureElements<FrameworkElement>(shell.ActiveDialog).ToArray();
        switch (request.GetProperty("value").GetString())
        {
            case "manual":
                var hours = request.GetProperty("hours").GetDouble();
                var days = request.GetProperty("daysAgo").GetInt32();
                if (!double.IsFinite(hours) || hours is < 0 or > 8784 || days is < 0 or > 30)
                    throw new InvalidDataException();
                controls.OfType<CalendarDatePicker>().Single().Date = DateTimeOffset.Now.AddDays(-days);
                controls.OfType<NumberBox>().Single().Value = hours;
                controls.OfType<SelectedFirstComboBox>().Single(c => c.Header as string == "方式").OptionIndex =
                    request.GetProperty("replace").GetBoolean() ? 1 : 0;
                break;
            case "source":
                var source = request.GetProperty("source").GetString() ?? "";
                var number = DirectMetadataIdentity.Normalize(source,
                    request.GetProperty("number").GetString() ?? "");
                controls.OfType<SelectedFirstComboBox>().Single(c => c.Header as string == "资料源").OptionIndex =
                    source == "bangumi" ? 0 : 1;
                controls.OfType<TextBox>().Single(c => c.Header as string == "作品编号或作品链接").Text = number;
                break;
            default: throw new InvalidDataException();
        }
    }

    private async Task InvokeButtonFixtureAsync(JsonElement request)
    {
        var id = request.GetProperty("value").GetString() ?? "";
        if (id is not ("SaveManualPlaytime" or "PreviewMetadataSource" or "ApplyMetadataSource" or
            "ScanLibrarySources" or "IgnoreAllSourceCandidates" or "WalkthroughRead"
            or "ResetGuideShortcut" or "SaveGuideSource" or "OpenGameAssistantSettings" or
                "OpenGameAssistantReading" or "GuideNoticeOpenGameTools")
            && !id.StartsWith("RestoreIgnored:", StringComparison.Ordinal)
            && !id.StartsWith("UndoManual:", StringComparison.Ordinal) &&
            id is not ("RemoveSource:bangumi" or "RemoveSource:vndb"))
            throw new InvalidDataException();
        if (id == "GuideNoticeOpenGameTools") await shell.Navigate(WorkspacePage.Status);
        var host = id switch
        {
            "ResetGuideShortcut" when shell.ViewModel.Page == WorkspacePage.Settings => (FrameworkElement)shell.SettingsView,
            "GuideNoticeOpenGameTools" => shell.StatusView,
            _ => shell.ActiveDialog
        };
        var button = FixtureElements<Button>(host).First(b => AutomationProperties.GetAutomationId(b) == id);
        if (button.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Action unavailable.");
        VisualTree.Invoke(button);
        await Task.Delay(200);
        await shell.Dialogs.PendingEdit;
    }

    private FrameworkElement CurrentFixtureView()
    {
        if (shell.ActiveDialog is { } dialog) return dialog;
        if (shell.LibraryView.ContextPresenterFixture() is { } menu) return menu;
        return shell.ViewModel.Page switch
        {
            WorkspacePage.Installations => shell.InstallationsPage,
            WorkspacePage.Import => shell.ImportView,
            WorkspacePage.Details => shell.DetailsPage,
            _ => contentHost.Content as FrameworkElement ?? shell.LibraryView
        };
    }

    private async Task WriteEvidenceAsync(FrameworkElement fixtureView)
    {
        var nodes = FixtureElements<FrameworkElement>(fixtureView).ToArray();
        var dialogNodes = shell.ActiveDialog is null ? [] : nodes;
        var elements = nodes.Select(x => new
        {
            type = x.GetType().Name,
            id = AutomationProperties.GetAutomationId(x),
            visible = x.Visibility.ToString(),
            width = x.ActualWidth,
            height = x.ActualHeight,
            isOn = x is ToggleSwitch toggle ? (bool?)toggle.IsOn : null,
            isEnabled = x is Control control ? (bool?)control.IsEnabled : null,
            position = x.TransformToVisual(fixtureView!).TransformPoint(new Windows.Foundation.Point()),
            text = x switch { TextBlock t => t.Text, ContentControl c when c.Content is string s => s, _ => "" }
        }).ToArray();
        var folders = shell.Folders.Sources;
        await output.WriteAsync("p1-evidence.json", new
        {
            dialog = shell.ActiveDialog?.Title is TextBlock title ? title.Text : shell.ActiveDialog?.Title,
            loaded = shell.ActiveDialog?.IsLoaded,
            elements,
            tools = dialogNodes.OfType<GameToolsView>().SingleOrDefault()?.Evidence,
            guide = dialogNodes.OfType<Views.WalkthroughReaderView>().SingleOrDefault()?.LayoutForFixture(),
            entries = shell.CurrentLibrary?.Entries.Length,
            candidates = folders.Candidates.Length,
            roots = folders.Sources.Length,
            notifications = new
            {
                recognitionVisible = shell.StatusView.HasTask("recognition"),
                recognitionText = recognition.ProgressText,
                recognitionMessage = recognition.Message,
                recognitionBusy = recognition.HasRecognitionWork,
                recognitionTotal = recognition.Progress.Total,
                discoveryOpen = shell.StatusView.HasNotice("source-discovery") || shell.StatusView.HasNotice("source-error"),
                discoveryTitle = shell.StatusView.NoticeTitle("source-error") ?? shell.StatusView.NoticeTitle("source-discovery"),
                menuItems = shell.LibraryView.ContextMenuEvidenceFixture()
            },
            ignored = folders.Sources.Sum(s => s.IgnoredCandidates.Length),
            sourceSettings = folders.Sources.Select(s => new
            {
                s.Id,
                kind = s.Kind.ToString(),
                s.ShowUnconfirmedSteam,
                ignored = s.IgnoredCandidates.Length
            }),
            sourceDiscovery = files.IsSourceDiscovery,
            importCandidates = files.Candidates.Count,
            importSelection = files.SelectedImportCount,
            installationDraft = files.Draft is null ? null : new
            {
                files.Draft.SaveFolder,
                files.Draft.MuteInBackground,
                files.Draft.UseSteam
            },
            stats = PlaytimeStatistics.Build(shell.CurrentLibrary?.Entries ?? [], TimeZoneInfo.Local),
            localReaders = dialogNodes.OfType<Views.LocalDocumentReaderView>().Select(v => new
            {
                id = AutomationProperties.GetAutomationId(v),
                reading = v.Evidence
            }).ToArray(),
            recentShellReady = shell.JumpListStatus.Ready,
            recentShellFailure = shell.JumpListStatus.Failure,
            testingOnly = true,
            productionAccess = false
        });
    }

    // Search in realization order, counting every visual towards the 2,000-node limit,
    // including non-matching wrappers. Production template lookup has different ordering.
    private async Task InspectPagesAsync(JsonElement request, string profileRoot)
    {
        if (shell.ActiveDialog is not null || shell.ViewModel.IsDirty)
            throw new InvalidOperationException("Clean Test workspace required.");
        var value = request.GetProperty("value").GetString();
        if (value == "scan-demo")
        {
            var parent = Directory.GetParent(profileRoot) ?? throw new InvalidOperationException();
            if (parent.Name != "argon-pages-20261014")
                throw new InvalidOperationException("Bounded visual fixture root required.");
            var scanRoot = Path.Combine(parent.FullName, "synthetic-new-games");
            await shell.Navigate(WorkspacePage.Import);
            await files.ScanAsync(scanRoot);
        }
        else if (value == "online-demo")
        {
            await shell.Navigate(WorkspacePage.Online);
            catalog.Online.Query = "CLANNAD";
            await catalog.Online.SearchAsync();
        }
        else if (value == "library-select-first")
        {
            if (shell.ViewModel.Page != WorkspacePage.Library) throw new InvalidOperationException();
            shell.LibraryView.SetSelectionModeTest(true);
            var list = FixtureElements<ListViewBase>(shell.LibraryView).Single(l => l.Name == (shell.ViewModel.Layout == "list"
                ? "GameList"
                : "GameGrid"));
            var game = list.Items.OfType<ShelfItem>().FirstOrDefault()
                ?? throw new InvalidOperationException("Test library must contain a game.");
            list.SelectedItems.Add(game);
        }
        else if (value?.StartsWith("settings-", StringComparison.Ordinal) == true)
        {
            if (shell.ViewModel.Page != WorkspacePage.Settings) throw new InvalidOperationException();
            shell.SettingsView.RevealSettingsTest(value);
        }
        else if (value == "clear-notice")
            shell.StatusView.ClearHistory();
        else throw new InvalidDataException("Unknown bounded page inspection.");
        await Task.Delay(200);
    }

    private async Task InspectDetailsAsync(JsonElement request)
    {
        // Read-only inspection of the isolated Test page. Invoke existing edit controls
        // without desktop input; this action cannot save a draft or launch a game.
        if (shell.ViewModel.Page != WorkspacePage.Details || shell.ActiveDialog is not null || shell.ViewModel.IsDirty)
            throw new InvalidOperationException("A clean Test details page is required.");
        var value = request.GetProperty("value").GetString();
        var controls = FixtureElements<FrameworkElement>(shell.DetailsPage).ToArray();
        if (value == "clear-notice")
            shell.StatusView.ClearHistory();
        else if (value == "long-notice")
        {
            // Fixed synthetic text exercises wrapping in the actual control, without
            // changing LaunchViewModel, bindings' source, installations or persistence.
            shell.StatusView.Post(new("启动游戏",
                "尚未选定启动程序。请从这部作品的游戏文件夹中选择正确的 exe、cmd 或 bat；如果路径已经移动，请在启动设置中更新位置并重新确认，然后再启动游戏。",
                InfoBarSeverity.Warning));
            await shell.Navigate(WorkspacePage.Status);
        }
        else if (value is "edit" or "finish")
        {
            var button = controls.OfType<Button>().Single(b => value == "edit"
                ? AutomationProperties.GetAutomationId(b) == "EditGame"
                : AutomationProperties.GetName(b) == "结束编辑");
            VisualTree.Invoke(button);
            await Task.Delay(200);
        }
        else if (value is "top" or "tags" or "characters" or "review" or "review-manual")
        {
            var scroll = controls.OfType<ScrollViewer>().Single(s => s.Name == "DetailsScroll");
            var y = 0d;
            if (value != "top")
            {
                FrameworkElement heading = value == "review-manual" ? controls.Single(t => t.Name == "ManualActions")
                    : value == "review" ? controls.Single(t => t.Name == "ReviewSection")
                    : controls.OfType<TextBlock>().Single(t => t.Text == (value == "tags" ? "标签" : "角色"));
                y = heading.TransformToVisual((UIElement)scroll.Content)
                    .TransformPoint(new Windows.Foundation.Point()).Y - 12;
            }
            scroll.ChangeView(null, Math.Max(0, y), null, true);
        }
        else throw new InvalidDataException("Unknown read-only details inspection.");
        await Task.Delay(200);
    }

    private async Task OpenStatisticsAsync(string? id)
    {
        if (!shell.CanNavigate || shell.Dialogs.Panel.Busy || shell.CurrentLibrary is not { } snapshot)
            return;
        StatisticsGameOption[] choices = [new(null, "全部作品"),
            .. snapshot.Entries.OrderBy(e => e.Name).Select(e => new StatisticsGameOption(e.Id, e.Name))];
        var choose = new SelectedFirstComboBox
        {
            Header = "作品",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            OptionsSource = choices,
            OptionIndex = Array.FindIndex(choices, option => option.Id == id)
        };
        var period = new SelectedFirstComboBox { Header = "统计区间", OptionIndex = 0 };
        period.Options.Add("最近 30 天 · 每日");
        period.Options.Add("最近 12 周 · 每周");
        var result = Panel();
        void Refresh()
        {
            result.Children.Clear();
            var selected = (choose.SelectedOption as StatisticsGameOption)?.Id;
            GameToolsView.DrawStatistics(result, PlaytimeStatistics.Build(snapshot.Entries
                .Where(x => selected is null || selected == x.Id), TimeZoneInfo.Local), period.OptionIndex == 1);
        }
        choose.OptionChanged += (_, _) => Refresh();
        period.OptionChanged += (_, _) => Refresh();
        Refresh();
        await shell.DialogOwner.ReadingDialog("游玩统计", Panel(choose, period, result)).ShowInShellAsync();
    }
}
