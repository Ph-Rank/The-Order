using System.Collections.Immutable;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;

using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;
public sealed partial class MainWindow
{
    private readonly LibrarySourcesService sources;
    private readonly WindowsLibrarySourcesWatcher sourceWatcher;
    private readonly LibraryExtrasClient extras;
    private readonly MetadataSourceClient metadataSources;
    private readonly WindowsLocalResources resources;
    private readonly CancellationTokenSource p1Lifetime = new();
    private readonly DispatcherTimer sourceTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly WindowsBackgroundAudio backgroundAudio = new();
    private Task audioOperation = Task.CompletedTask;
    private DateTimeOffset lastAudioCheck;
    private ContentDialog? p1Dialog;
    private Task p1Operation = Task.CompletedTask, sourceOperation = Task.CompletedTask;
    private bool p1Stopping;
    private string? sourceError, recentSignature;
    private LibrarySnapshot? recentSnapshot;
    private bool? recentShellReady;
    private string? recentShellFailure;
    private DateTimeOffset lastFullSourceScan;
    private void ConfigureP1Pages()
    {
        libraryPage.OpenSources = settingsPage.OpenLibrarySources = OpenSourcesAsync;
        importPage.OpenLibrarySources = OpenSourcesAsync;
        importPage.OpenLibrary = () => Navigate(WorkspacePage.Library);
        importPage.IgnoreDiscovered = IgnoreDiscoveredAsync;
        libraryPage.OpenLaunchSettings = OpenLaunchSettingsAsync;
        detailsPage.OpenLaunchSettings = async () => { if (ViewModel.SelectedId is { } id) await OpenLaunchSettingsAsync(id); };
        libraryPage.OpenStatistics = () => Navigate(WorkspacePage.Statistics); libraryPage.ConfigureP1();
        detailsPage.OpenGameTools = async () => { if (ViewModel.SelectedId is { } id && await ResolveUnsavedAsync()) await OpenGameToolsAsync(id); };
        installationsPage.LocalResources = resources;
        sourceTimer.Tick += async (_, _) => { if (!p1Stopping && sourceOperation.IsCompleted) await (sourceOperation = CheckSourcesAsync()); };
    }
    private async Task InitializeP1Async()
    {
        if (p1Stopping) return;
        try
        {
            await sources.InitializeAsync(p1Lifetime.Token);
            if (p1Stopping) return;
            sourceWatcher.Refresh();
            if (!sources.Sources.IsEmpty) statusPage.SetTask("source-scan", "检查游戏库目录", "");
            await sources.ScanAsync(true, p1Lifetime.Token);
            lastFullSourceScan = DateTimeOffset.UtcNow;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { sourceError = "库目录配置无法读取，原文件已保留。"; }
        finally { statusPage.ClearTask("source-scan"); }
        if (!p1Stopping) { ShowSourceState(); sourceTimer.Start(); UpdateRecentGames(); }
    }
    private async Task CheckSourcesAsync()
    {
        try
        {
            sourceWatcher.Refresh(); bool full = DateTimeOffset.UtcNow - lastFullSourceScan >= TimeSpan.FromMinutes(15);
            await sources.ScanAsync(full, p1Lifetime.Token, watchedOnly: true); if (full) lastFullSourceScan = DateTimeOffset.UtcNow;
            if (!p1Stopping) { ShowSourceState(); UpdateRecentGames(); }
        }
        catch (OperationCanceledException) { }
        catch { if (!p1Stopping) { sourceError = "库目录检查未完成，已有书架保留。"; ShowSourceState(); } }
    }
    private void ShowSourceState()
    {
        var count = sources.Candidates.Length;
        statusPage.SetNotice("source-discovery", count > 0
            ? new("自动发现游戏", $"发现 {count} 个可导入的新游戏。", InfoBarSeverity.Informational,
                new("选择要导入的游戏", ReviewDiscoveredGamesAsync, "ReviewStatusDiscovery"),
                new("忽略这批", IgnoreStatusDiscoveryAsync, "IgnoreStatusDiscovery"))
            : null);
        statusPage.SetNotice("source-error", sourceError is null ? null
            : new("游戏文件夹检查", sourceError, InfoBarSeverity.Error, new("查看文件夹设置", OpenSourcesAsync)));
    }

    private async Task ReviewDiscoveredGamesAsync()
    {
        if (p1Stopping || commandsBlocked || navigating || !ViewModel.CanEdit || !await ResolveUnsavedAsync()) return;
        if (p1Stopping || commandsBlocked || navigating || sources.Candidates.IsEmpty) return;
        files.ReviewDiscovered(sources.Candidates);
        await Navigate(WorkspacePage.Import);
    }

    private Task IgnoreStatusDiscoveryAsync()
    {
        var pending = sources.Candidates;
        return pending.IsEmpty ? Task.CompletedTask : IgnoreDiscoveredAsync(pending);
    }
    private async Task IgnoreDiscoveredAsync(ImmutableArray<ScanCandidate> candidates)
    {
        if (p1Stopping || commandsBlocked) return;
        try
        {
            await sources.IgnoreAsync(candidates, p1Lifetime.Token); sourceError = null;
            if (ViewModel.Page == WorkspacePage.Import && files.IsSourceDiscovery) files.ReviewDiscovered(sources.Candidates);
        }
        catch { sourceError = "忽略记录未能保存，请重新检查库目录后重试。"; throw; }
        finally { if (!p1Stopping) ShowSourceState(); }
    }
    private async Task OpenLaunchSettingsAsync(string id)
    {
        if (p1Stopping || commandsBlocked || p1Dialog is not null || !ViewModel.CanEdit) return;
        await installationNavigation.OpenAsync(id, ResolveUnsavedAsync, async () =>
        {
            if (files.GameId != id || files.Installations is not { } installations) return;
            await Navigate(WorkspacePage.Installations);
            var selected = installations.Rows.FirstOrDefault(r => r.Preferred) ?? installations.Rows.FirstOrDefault();
            if (selected is not null) files.Edit(selected);
            await installationsPage.ShowLaunchHelpersAsync();
        });
    }
    private void UpdateRecentGames()
    {
        if (Program.Profile is not { } profile || extras.Snapshot is not { } snapshot) return;
        // Isolated workloads can keep their synthetic entries out of the Windows user's Jump List.
        if (performanceFixture || (profile.Manifest.ProfileKind == NativeProfileKind.Test
            && Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_SKIP_TEST_JUMP_LIST") == "1")) return;
        if (ReferenceEquals(snapshot, recentSnapshot)) return;
        var rows = RecentGameActivation.Recent(snapshot.Entries); var signature = string.Join('|', rows.Select(e => e.Id + ":" + e.LastPlayedAt + ":" + e.Name));
        recentSnapshot = snapshot;
        if (signature == recentSignature) return;
        try { WindowsRecentGames.Update(profile, rows); recentSignature = signature; recentShellReady = true; recentShellFailure = null; }
        catch (Exception e) { recentSignature = signature; recentShellReady = false; recentShellFailure = e.GetType().Name; } // Shell policy failure cannot block the bookshelf.
    }
    internal async Task ActivateRecentGameAsync(RecentGameActivation request)
    {
        if (!await startupFinished.Task) return;
        if (p1Stopping || commandsBlocked || !startupReady || Program.Profile is not { } profile
            || !request.Matches(profile.Manifest.ProfileId, profile.Manifest.StoreId, profile.Manifest.ProfileKind.ToString(), profile.Root)) return;
        if (extras.Snapshot?.Entries.FirstOrDefault(e => e.Id == request.GameId) is not { } entry) { ShowLifecycleError("此最近游玩项目已移除，请从书架选择其他作品。"); return; }
        if (p1Dialog is not null || !await ResolveUnsavedAsync()) return;
        await QuickLaunchAsync(new GameSummary(entry.Id, entry.Name, entry.Status, entry.PersonalRating, entry.Favorite,
            string.Join(" / ", entry.Categories), entry.Installations.Length, entry.EffectivePlaySeconds)
            { LastPlayedAt = entry.LastPlayedAt, HasPlayHistory = entry.PlayCount > 0, CatalogWorkId = entry.Metadata?.Id });
    }
    private Task? p1Disposal;
    private void RefreshBackgroundAudio()
    {
        if (audioSmokeFixture) return; // Only the marked Test audio proof owns this interval.
        if (p1Stopping || !audioOperation.IsCompleted || DateTimeOffset.UtcNow - lastAudioCheck < TimeSpan.FromSeconds(1)) return;
        lastAudioCheck = DateTimeOffset.UtcNow;
        var session = Sessions.Session;
        var native = session?.Session?.Native;
        var installation = native is null ? null : Sessions.Library?.Entries.FirstOrDefault(e => e.Id == native.GameId)
            ?.Installations.FirstOrDefault(i => i.Id == native.InstallationId);
        bool enabled = native?.Lifecycle == SessionLifecycle.Open
            && session?.Tracking is SessionTracking.LaunchScope or SessionTracking.CurrentProcessOnly
            && installation is not null && launchPolicy.BackgroundMute(installation);
        audioOperation = backgroundAudio.UpdateAsync(session?.Current, enabled);
    }
    private Task StopP1Async() => p1Disposal ??= StopCoreP1Async();
    private async Task StopCoreP1Async()
    {
        p1Stopping = true; startupFinished.TrySetResult(false); sourceTimer.Stop(); p1Dialog?.Hide(); p1Lifetime.Cancel();
        statisticsPage?.Dispose();
        await audioOperation; await backgroundAudio.DisposeAsync();
        if (initialization is not null) await initialization; await backgroundInitialization;
        await Task.WhenAll(p1Operation, sourceOperation); sourceWatcher.Dispose(); await sources.DisposeAsync(); p1Lifetime.Dispose();
    }
    private ContentDialog Dialog(string title, UIElement content)
        => new() { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = title, Content = new ScrollViewer { Content = content, MaxHeight = 550, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch }, CloseButtonText = "关闭" };
    private static TextBlock Label(string text, double size = 14) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
    private static StackPanel Panel(params UIElement[] children) { var panel = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch }; foreach (var child in children) panel.Children.Add(child); return panel; }
    private static Button ActionButton(string text, Func<Task> action, string? id = null, Func<bool>? canExecute = null)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left };
        if (id is not null) AutomationProperties.SetAutomationId(button, id);
        button.IsEnabled = canExecute?.Invoke() ?? true;
        button.Click += async (_, _) => { if (!button.IsEnabled) return; button.IsEnabled = false; try { await action(); } finally { button.IsEnabled = canExecute?.Invoke() ?? true; } }; return button;
    }
    private async Task RunP1Async(TextBlock notice, Func<Task> action, CancellationToken cancellation)
    {
        if (p1Stopping) return;
        if (!p1Operation.IsCompleted) { notice.Text = "上一项操作尚未完成，请稍后再试。"; return; }
        async Task Run()
        {
            try { notice.Text = "正在处理…"; cancellation.ThrowIfCancellationRequested(); await action(); }
            catch (OperationCanceledException) { notice.Text = "已取消，已开始保存的修改会完成保存。"; }
            catch (InvalidDataException e) { notice.Text = e.Message; }
            catch (Exception) { notice.Text = "未能完成，请检查路径或网络后重试。原书架保留。"; }
        }
        await (p1Operation = Run());
    }
    private async Task OpenSourcesAsync()
    {
        if (p1Stopping || p1Dialog is not null || !await ResolveUnsavedAsync()) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(p1Lifetime.Token);
        var notice = Label(sourceError ?? "");
        notice.Visibility = string.IsNullOrWhiteSpace(notice.Text) ? Visibility.Collapsed : Visibility.Visible;
        notice.RegisterPropertyChangedCallback(TextBlock.TextProperty, (sender, _) =>
        { var text = (TextBlock)sender; text.Visibility = string.IsNullOrWhiteSpace(text.Text) ? Visibility.Collapsed : Visibility.Visible; });
        AutomationProperties.SetAutomationId(notice, "LibrarySourcesStatus");
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        var rows = Panel(); var actions = new Views.TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        Button? scanButton = null, ignoreButton = null, importButton = null;
        bool import = false;
        ToggleSwitch SourceToggle(LibrarySource source, string header, Func<LibrarySource, bool> read, Func<bool, Task> save)
        {
            var toggle = new ToggleSwitch { Header = header, IsOn = read(source) };
            bool synchronizing = false;
            toggle.Toggled += async (_, _) =>
            {
                if (synchronizing) return;
                var requested = toggle.IsOn;
                toggle.IsEnabled = false;
                try { await RunP1Async(notice, () => save(requested), cancel.Token); }
                finally
                {
                    // A busy dialog can reject the operation, and persistence can fail.
                    // Always display the committed value without creating another write.
                    synchronizing = true;
                    try
                    {
                        var committed = sources.Sources.FirstOrDefault(s => s.Id == source.Id);
                        toggle.IsOn = committed is not null && read(committed);
                        toggle.IsEnabled = committed is not null && !p1Stopping && !cancel.IsCancellationRequested;
                    }
                    finally { synchronizing = false; }
                }
            };
            return toggle;
        }
        async Task Refresh()
        {
            rows.Children.Clear();
            if (sources.Sources.IsEmpty) rows.Children.Add(Label("还没有添加文件夹。添加后，新发现的游戏会在书架提醒你，由你选择是否导入。"));
            foreach (var source in sources.Sources)
            {
                var scan = sources.Scans.FirstOrDefault(x => x.SourceId == source.Id);
                var watch = SourceToggle(source, "发现新游戏时提醒我", s => s.Watch, async enabled =>
                { await sources.ConfigureAsync(source.Id, enabled, cancel.Token); sourceWatcher.Refresh(); await Refresh(); notice.Text = enabled ? "已开启自动发现。新游戏会先提醒，不会自动加入书架。" : "已暂停此文件夹的自动发现，仍可手动检查。"; });
                watch.OnContent = "开启"; watch.OffContent = "暂停";
                var card = Panel(Label(source.Kind == LibrarySourceKind.Steam ? "Steam 游戏库" : "游戏库文件夹", 16), Label(source.Root.StoredPath), Label(scan?.Message ?? "尚未检查，点击“检查新游戏”。"), watch);
                if (source.Kind == LibrarySourceKind.Steam)
                {
                    var showAll = SourceToggle(source, "显示类型未确认的 Steam 游戏", s => s.ShowUnconfirmedSteam, async enabled =>
                    { await sources.ConfigureDiscoveryAsync(source.Id, enabled, cancellation: cancel.Token); await Refresh(); notice.Text = enabled ? "已显示类型未确认的游戏，请在导入列表中挑选。" : "仅显示视觉小说目录已收录的作品。"; });
                    AutomationProperties.SetAutomationId(showAll, "ShowUnconfirmedSteam:" + source.Id);
                    card.Children.Add(showAll);
                    card.Children.Add(Label("默认只列出视觉小说目录已收录的游戏。找不到某款游戏时，可打开此选项。"));
                }
                if (!source.IgnoredCandidates.IsEmpty) card.Children.Add(ActionButton($"恢复已忽略游戏的提醒（{source.IgnoredCandidates.Length}）", () => RunP1Async(notice, async () =>
                { await sources.ConfigureDiscoveryAsync(source.Id, restoreIgnored: true, cancellation: cancel.Token); await Refresh(); notice.Text = "已恢复提醒，可重新选择要导入的游戏。"; }, cancel.Token), "RestoreIgnored:" + source.Id));
                card.Children.Add(ActionButton("从自动发现中移除此文件夹", async () => await RunP1Async(notice, async () => { await sources.ConfigureAsync(source.Id, null, cancel.Token); sourceWatcher.Refresh(); await Refresh(); notice.Text = "已停止检查此文件夹。书架中的游戏和磁盘文件均保留。"; }, cancel.Token)));
                rows.Children.Add(new Border { Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SurfaceStyle"], Padding = new Thickness(16), Child = card });
            }
            if (scanButton is not null) scanButton.IsEnabled = !sources.Sources.IsEmpty;
            if (ignoreButton is not null)
            {
                ignoreButton.Visibility = sources.Candidates.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
                ignoreButton.IsEnabled = !sources.Candidates.IsEmpty;
            }
            if (importButton is not null)
            {
                importButton.Content = sources.Candidates.IsEmpty ? "暂无待导入游戏" : $"选择要导入的游戏（{sources.Candidates.Length}）";
                importButton.IsEnabled = !sources.Candidates.IsEmpty;
            }
            ShowSourceState(); await Task.CompletedTask;
        }
        async Task Add(LibrarySourceKind kind) => await RunP1Async(notice, async () =>
        {
            if (await PickFolder() is not { } path) { notice.Text = "已取消选择。"; return; }
            await sources.AddAsync(path, kind, cancel.Token); sourceWatcher.Refresh(); await sources.ScanAsync(true, cancel.Token, waitForTurn: true); sourceError = null; await Refresh(); notice.Text = sources.Candidates.IsEmpty ? "文件夹已添加，本次没有发现可导入的新游戏。" : $"文件夹已添加，发现 {sources.Candidates.Length} 个新游戏。请继续选择要导入的游戏。";
        }, cancel.Token);
        actions.Children.Add(ActionButton("添加游戏库文件夹", () => Add(LibrarySourceKind.Folder), "AddFolderSource"));
        actions.Children.Add(ActionButton("添加 Steam 库", () => Add(LibrarySourceKind.Steam), "AddSteamSource"));
        scanButton = ActionButton("检查新游戏", () => RunP1Async(notice, async () => { await sources.ScanAsync(true, cancel.Token, waitForTurn: true); sourceError = null; await Refresh(); notice.Text = sources.Candidates.IsEmpty ? "检查完成，暂无待导入的新游戏。" : $"发现 {sources.Candidates.Length} 个新游戏，请选择要加入书架的游戏。"; }, cancel.Token), "ScanLibrarySources", () => !sources.Sources.IsEmpty);
        actions.Children.Add(scanButton);
        ignoreButton = ActionButton("不再提醒这批游戏", () => RunP1Async(notice, async () =>
        { var pending = sources.Candidates; if (!pending.IsEmpty) await IgnoreDiscoveredAsync(pending); await Refresh(); notice.Text = "这批游戏将不再提醒。可在对应文件夹中恢复提醒。"; }, cancel.Token), "IgnoreAllSourceCandidates", () => !sources.Candidates.IsEmpty);
        importButton = ActionButton("选择要导入的游戏", () => { import = true; p1Dialog?.Hide(); return Task.CompletedTask; }, "ReviewSourceImport", () => !sources.Candidates.IsEmpty);
        importButton.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        var reviewActions = new Views.TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 }; reviewActions.Children.Add(importButton); reviewActions.Children.Add(ignoreButton);
        var dialog = Dialog("自动发现游戏", Panel(Label("添加常用游戏库，新游戏会先提醒，再由你选择加入书架。"), actions,
            Label("游戏库请选择存放游戏的文件夹；Steam 库请选择包含 steamapps 的文件夹。"), notice, reviewActions, rows)); p1Dialog = dialog;
        dialog.Closing += (_, _) => cancel.Cancel();
        try { await sources.InitializeAsync(cancel.Token); await Refresh(); await dialog.ShowInShellAsync(); }
        catch (Exception) { sourceError = "库目录配置无法读取，原文件已保留。"; ShowSourceState(); }
        finally { p1Dialog = null; }
        if (import && !p1Stopping && !commandsBlocked) { files.ReviewDiscovered(sources.Candidates); await Navigate(WorkspacePage.Import); }
    }
    private async Task OpenStatisticsAsync(string? id)
    {
        if (p1Dialog is not null || extras.Snapshot is not { } snapshot) return;
        var choose = new SelectedFirstComboBox { Header = "作品", HorizontalAlignment = HorizontalAlignment.Stretch }; choose.Options.Add(new ComboBoxItem { Content = "全部作品" });
        foreach (var game in snapshot.Entries.OrderBy(e => e.Name)) choose.Options.Add(new ComboBoxItem { Content = game.Name, Tag = game.Id });
        choose.OptionIndex = id is null ? 0 : choose.Options.Cast<ComboBoxItem>().ToList().FindIndex(x => (string?)x.Tag == id);
        var period = new SelectedFirstComboBox { Header = "统计区间", OptionIndex = 0 }; period.Options.Add("最近 30 天 · 每日"); period.Options.Add("最近 12 周 · 每周");
        var result = Panel(); void Refresh()
        {
            result.Children.Clear(); var selected = (choose.SelectedOption as ComboBoxItem)?.Tag as string;
            DrawStatistics(result, snapshot.Entries.Where(x => selected is null || selected == x.Id), period.OptionIndex == 1);
        }
        choose.OptionChanged += (_, _) => Refresh(); period.OptionChanged += (_, _) => Refresh(); Refresh();
        var dialog = Dialog("游玩统计", Panel(choose, period, result)); p1Dialog = dialog; try { await dialog.ShowInShellAsync(); } finally { p1Dialog = null; }
    }
    private static void DrawStatistics(StackPanel target, IEnumerable<LibraryEntry> entries, bool weeks)
    {
        var report = PlaytimeStatistics.Build(entries, TimeZoneInfo.Local); var today = DateOnly.FromDateTime(DateTime.Today); int count = weeks ? 12 : 30;
        var start = weeks ? today.AddDays(-((int)today.DayOfWeek + 6) % 7).AddDays(-77) : today.AddDays(-29);
        var totals = Enumerable.Range(0, count).Select(i => (Date: start.AddDays(i * (weeks ? 7 : 1)), Seconds: report.Days.Where(x => x.Date >= start.AddDays(i * (weeks ? 7 : 1)) && x.Date < start.AddDays((i + 1) * (weeks ? 7 : 1))).Sum(x => x.Seconds))).ToArray();
        target.Children.Add(Label($"累计 {report.TotalSeconds / 3600d:0.##} 小时 · 当前区间 {totals.Sum(x => x.Seconds) / 3600d:0.##} 小时", 16));
        var chart = new Grid { Height = 165, ColumnSpacing = 3 }; var max = Math.Max(1, totals.Max(x => x.Seconds));
        for (int i = 0; i < totals.Length; i++)
        {
            chart.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); var bar = new Border { Height = Math.Max(1, totals[i].Seconds * 140d / max), VerticalAlignment = VerticalAlignment.Bottom, Margin = new(0, 0, 0, 20), CornerRadius = new(2), Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["AccentFillColorDefaultBrush"] };
            Grid.SetColumn(bar, i); var text = $"{totals[i].Date:MM-dd} · {totals[i].Seconds / 3600d:0.##} 小时"; AutomationProperties.SetName(bar, text); ToolTipService.SetToolTip(bar, text); chart.Children.Add(bar);
        }
        target.Children.Add(chart); target.Children.Add(Label($"{start:MM-dd} — {today:MM-dd}（本地时间）"));
        if (report.UnknownSeconds > 0) target.Children.Add(Label($"另有 {report.UnknownSeconds / 3600d:0.##} 小时缺少可归属日期，已计入累计。"));
        if (report.Days.Any(x => x.Estimated)) target.Children.Add(Label("跨日记录按各天经过时间分配；未保存暂停区间的旧记录为估算。"));
    }
    private async Task OpenGameToolsAsync(string id, bool showAssistant = false)
    {
        if (p1Stopping || p1Dialog is not null) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(p1Lifetime.Token);
        var details = await extras.LoadAsync(id, cancel.Token); var notice = Label(""); var workspace = new Views.GameToolsView();
        bool openAssistantSettings = false;
        bool hasNotes = false;
        Action? updateAssistantStatus = null;
        Task<string?> PickReadingFile()
        {
            var current = Sessions.Session?.Session?.Native;
            var installation = current?.GameId == id && current.Lifecycle == SessionLifecycle.Open ? current.InstallationId : null;
            var folder = LocalReadingPickerFolder.Select(details.Entry, installation, Directory.Exists);
            return PickFileInFolder(folder, LocalDocuments.Extensions.ToArray());
        }
        notice.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        notice.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => notice.Visibility = string.IsNullOrWhiteSpace(notice.Text) ? Visibility.Collapsed : Visibility.Visible);
        var walkthroughWork = details.Entry.Metadata?.Id;
        using var networkGuide = walkthroughReader is null ? null : new Views.WalkthroughReaderView(walkthroughReader,
            walkthroughWork, () => online.AuthGeneration,
            () => extras.Snapshot?.Entries.FirstOrDefault(entry => entry.Id == id)?.Metadata?.Id == walkthroughWork);
        int visibleRecords = 20;
        var time = Panel(); var guides = Panel(); var metadata = Panel(); var layers = Panel(); var records = Panel(); var chart = Panel();
        var sessionRows = Panel(); var correctionRows = Panel();
        var historyPageFooter = new Views.ScrollPageFooter();
        var readingService = walkthroughSessions;
        Views.LocalDocumentReaderView? LocalPreview(int channel) => readingService is null ? null : new(readingService.OpenLocalFileAsync,
            file => readingService.ReadingPosition(id, channel, file.Path),
            (file, page, progress, zoom, touch) => readingService.RememberReadingPosition(id, channel, file.Path, page, progress, zoom, touch),
            files => readingService.LastReadingFile(id, channel, files));
        using var localPreview = LocalPreview(1);
        using var notePreview = LocalPreview(2);
        historyPageFooter.LoadNext = () => { var start = visibleRecords; visibleRecords += 20; DrawHistory(start); return Task.CompletedTask; };
        if (localPreview is not null) AutomationProperties.SetAutomationId(localPreview, "LocalGuideReader");
        if (notePreview is not null) AutomationProperties.SetAutomationId(notePreview, "LocalNotesReader");
        var notes = Panel();
        workspace.PageSelected += async key => { if (key != "local") localPreview?.Remember(); if (key != "notes") notePreview?.Remember(); if (key == "local" && localPreview is not null) await localPreview.EnsureReadingAsync(); else if (key == "notes" && notePreview is not null) await notePreview.EnsureReadingAsync(); };
        workspace.AddPage("time", "游玩记录", time);
        if (networkGuide is not null) workspace.AddPage("network", "网络攻略", networkGuide, scroll: false);
        if (walkthroughSessions is { } companion)
        {
            var source = new SelectedFirstComboBox { Header = "本作品的攻略来源", OptionIndex = companion.SourceFor(id), IsEnabled = companion.CanConfigure };
            source.Options.Add("网络攻略（默认）"); source.Options.Add("本地攻略");
            var companionStatus = Label("");
            AutomationProperties.SetAutomationId(companionStatus, "GameAssistantSessionStatus");
            AutomationProperties.SetLiveSetting(companionStatus, AutomationLiveSetting.Polite);
            var saveSource = ActionButton("保存攻略来源", async () =>
            {
                source.IsEnabled = false;
                try
                {
                    await companion.ConfigureSourceAsync(id, source.OptionIndex);
                    notice.Text = "已保存攻略来源。";
                }
                catch { notice.Text = "攻略来源未能保存，请重试。"; }
                finally { source.IsEnabled = companion.CanConfigure; }
            }, "SaveGuideSource", () => companion.CanConfigure);
            var openSettings = ActionButton("助手设置", () =>
            {
                openAssistantSettings = true;
                p1Dialog?.Hide();
                return Task.CompletedTask;
            }, "OpenGameAssistantSettings");
            string ReadingTab()
            {
                bool networkReady = networkGuide?.Model.Items.IsEmpty == false;
                if (!details.Entry.GuidePaths.IsEmpty && (companion.SourceFor(id) == 1 || !networkReady)) return "local";
                if (hasNotes && !networkReady) return "notes";
                return networkGuide?.Model.WorkId is not null ? "network" : "local";
            }
            var openReading = ActionButton("打开攻略", () =>
            {
                workspace.Select(ReadingTab());
                return Task.CompletedTask;
            }, "OpenGameAssistantReading");
            updateAssistantStatus = () =>
            {
                var current = companion.NoticeFor(id);
                string message = !companion.CanConfigure ? companion.Message : !companion.Enabled ? "游戏内助手已关闭。"
                    : current?.Message ?? "从书架启动游戏后，可在这里查看助手状态。";
                if (companionStatus.Text != message) companionStatus.Text = message;
                openSettings.Content = current?.Action == GuideLaunchAction.ChangeShortcut ? "更改快捷键" : "助手设置";
                openReading.Visibility = current?.Action == GuideLaunchAction.OpenReading ? Visibility.Visible : Visibility.Collapsed;
                if (openReading.Visibility == Visibility.Visible)
                    openReading.Content = ReadingTab() == "notes" ? "打开说明文件" : "打开攻略";
            };
            var companionActions = new Views.TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
            companionActions.Children.Add(openReading);
            companionActions.Children.Add(openSettings);
            ToolTipService.SetToolTip(source, "没有网络攻略时会自动使用本地攻略。");
            var statusHeading = Label("本次助手状态", 16);
            statusHeading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            AutomationProperties.SetHeadingLevel(statusHeading, AutomationHeadingLevel.Level2);
            var statusCard = new Border
            {
                Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SurfaceStyle"],
                Padding = new Thickness(14, 12, 14, 12),
                Child = Panel(statusHeading, companionStatus, companionActions)
            };
            workspace.AddPage("overlay", "游戏内助手", Panel(statusCard, source, saveSource));
        }
        async Task Commit(Func<LibraryExtrasDetails, CancellationToken, Task<ClientResult>> action)
        {
            var result = await ViewModel.ExecuteFileMutationAsync(async token => { using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancel.Token); return await action(details, linked.Token); }, id, preserveSelection: true); notice.Text = result.Message;
            if (result.IsCommitted) { details = await extras.LoadAsync(id, CancellationToken.None); RefreshTime(); RefreshGuides(); RefreshLayers(); if (walkthroughSessions is { } companion) await companion.RefreshLocalFilesAsync(id, cancel.Token); }
        }
        var date = new CalendarDatePicker { CornerRadius = new(8), MinHeight = 34, Header = "日期", Date = DateTimeOffset.Now, MaxDate = DateTimeOffset.Now, MinDate = new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var hours = new NumberBox { Header = "小时", Minimum = 0, Maximum = 8784, Value = 1, SmallChange = .5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var mode = new SelectedFirstComboBox { Header = "方式", OptionIndex = 0 }; mode.Options.Add("补记时长"); mode.Options.Add("将当天时长修正为"); var note = new TextBox { Header = "备注（可选）", MaxLength = 2000 };
        void RefreshTime()
        {
            chart.Children.Clear(); DrawStatistics(chart, [details.Entry], false);
            DrawHistory(0);
        }
        void DrawHistory(int start)
        {
            var recorded = details.Entry.RecordedSessions;
            if (start == 0)
            {
                records.Children.Clear(); sessionRows.Children.Clear(); correctionRows.Children.Clear();
                if (!recorded.IsEmpty) { records.Children.Add(Label("最近游玩", 16)); records.Children.Add(sessionRows); }
                if (!details.Entry.ManualPlaytime.IsEmpty) { records.Children.Add(Label("时长修正", 16)); records.Children.Add(correctionRows); }
                if (records.Children.Count == 0) records.Children.Add(Label("还没有游玩记录。"));
            }
            var sessions = recorded.Reverse().Take(visibleRecords).Skip(start);
            foreach (var session in sessions)
                {
                    var started = DateTimeOffset.TryParse(session.StartedAt, out var stamp) ? stamp.ToLocalTime().ToString("yyyy-MM-dd  HH:mm") : "日期未记录";
                    var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 7, 0, 7) };
                    row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    row.Children.Add(Label(started)); var duration = Label(Views.StatisticsPage.Hours(session.Seconds)); Grid.SetColumn(duration, 1); row.Children.Add(duration);
                    sessionRows.Children.Add(row);
                    if (start > 0) Views.InteractionMotion.RevealContent(row, .72f);
            }
            foreach (var row in details.Entry.ManualPlaytime.Reverse().Take(visibleRecords).Skip(start))
            {
                var line = Label($"{row.Date} · {row.Seconds / 3600d:+0.##;-0.##;0} 小时 · {row.Note}" + (row.Undone ? "（已撤回）" : ""));
                var panel = Panel(line); if (!row.Undone) panel.Children.Add(ActionButton("撤回这条修正", () => RunP1Async(notice, () => Commit((d, token) => extras.UndoAsync(d, row.Id, token)), cancel.Token), "UndoManual:" + row.Id)); correctionRows.Children.Add(panel);
                if (start > 0) Views.InteractionMotion.RevealContent(panel, .72f);
            }
            historyPageFooter.Update(visibleRecords < Math.Max(details.Entry.ManualPlaytime.Length, recorded.Length) ? visibleRecords : (int?)null);
        }
        var correction = Panel(date, mode, hours, note);
        correction.Children.Add(ActionButton("保存时长", () => RunP1Async(notice, async () =>
        { if (date.Date is not { } selected || !double.IsFinite(hours.Value)) throw new InvalidDataException("请选择日期和有效时长。"); await Commit((d, token) => extras.TimeAsync(d, DateOnly.FromDateTime(selected.DateTime), checked((long)Math.Round(hours.Value * 3600)), note.Text, mode.OptionIndex == 1, token)); }, cancel.Token), "SaveManualPlaytime"));
        time.Children.Add(chart); time.Children.Add(records); time.Children.Add(historyPageFooter);
        var correctionSection = new Views.SmoothExpander { Header = "补记或修正时长", Content = correction, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(correctionSection, "ManualPlaytimeEditor"); time.Children.Add(correctionSection);
        RefreshTime();
        void RefreshGuides()
        {
            guides.Children.Clear(); guides.Children.Add(ActionButton("添加攻略文件", () => RunP1Async(notice, async () =>
            { if (await PickReadingFile() is { } path) { await resources.ValidateGuideAsync(path, cancel.Token); await Commit((d, token) => extras.GuideAsync(d, path, token)); } else notice.Text = "已取消选择。"; }, cancel.Token), "AddLocalGuide"));
            var fileManagement = Panel();
            foreach (var path in details.Entry.GuidePaths)
            {
                var actions = new Views.TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
                if (localPreview is not null) actions.Children.Add(ActionButton("在程序内阅读", () => RunP1Async(notice, () => localPreview.SetFilesAsync(details.Entry.GuidePaths.Select(p => new LocalReadingFile(p, Path.GetFileName(p), "guide")).ToImmutableArray(), path), cancel.Token)));
                actions.Children.Add(ActionButton("用系统程序打开", () => RunP1Async(notice, async () => { await resources.OpenGuideAsync(path); notice.Text = "已交给系统默认程序打开。"; }, cancel.Token)));
                actions.Children.Add(ActionButton("更换攻略文件", () => RunP1Async(notice, async () => { if (await PickReadingFile() is { } replacement) { await resources.ValidateGuideAsync(replacement, cancel.Token); await Commit((d, token) => extras.ReplaceGuideAsync(d, path, replacement, token)); } else notice.Text = "已取消，攻略文件未更换。"; }, cancel.Token)));
                actions.Children.Add(ActionButton("移除攻略链接", () => RunP1Async(notice, () => Commit((d, token) => extras.GuideAsync(d, null, token, path)), cancel.Token)));
                var file = Label(Path.GetFileName(path), 15); ToolTipService.SetToolTip(file, path);
                var location = new Views.SmoothExpander { Header = "文件位置", Content = Label(path), HorizontalAlignment = HorizontalAlignment.Stretch };
                fileManagement.Children.Add(Panel(file, actions, location));
            }
            if (details.Entry.GuidePaths.Length > 0) guides.Children.Add(fileManagement);
            if (localPreview is not null) _ = localPreview.SetFilesAsync(details.Entry.GuidePaths.Select(p => new LocalReadingFile(p, Path.GetFileName(p), "guide")).ToImmutableArray(), load: workspace.SelectedKey == "local");
        }
        RefreshGuides();
        var provider = new SelectedFirstComboBox { Header = "资料源", OptionIndex = 0 }; provider.Options.Add("Bangumi"); provider.Options.Add("VNDB"); var identifier = new TextBox { Header = "作品编号或作品链接", MaxLength = 500 };
        var fill = new CheckBox { Content = "仅补全缺失字段", IsChecked = true }; var fields = Panel(); var previewText = Label(""); WorkMetadata? preview = null; string previewProvider = "", previewId = "";
        var apply = ActionButton("确认应用所选字段", () => RunP1Async(notice, async () =>
        { if (preview is null || previewProvider != (provider.OptionIndex == 0 ? "bangumi" : "vndb") || previewId != DirectMetadataIdentity.Normalize(previewProvider, identifier.Text)) throw new InvalidDataException("编号或资料源已变化，请重新读取预览。"); var selected = fields.Children.OfType<CheckBox>().Where(x => x.IsChecked == true).Select(x => (string)x.Tag).ToImmutableArray(); if (selected.IsEmpty) throw new InvalidDataException("请选择要应用的字段。"); await Commit((d, token) => metadataSources.ApplyAsync(d, previewProvider, previewId, preview, selected, fill.IsChecked == true, token)); }, cancel.Token), "ApplyMetadataSource"); apply.IsEnabled = false;
        void RefreshLayers()
        {
            layers.Children.Clear(); foreach (var layer in details.Entry.MetadataMix?.Layers ?? [])
            {
                layers.Children.Add(Panel(Label($"{layer.Source} · {layer.SourceId} · {string.Join("、", layer.Fields.Select(FieldName))}"),
                    ActionButton("撤回此资料源", () => RunP1Async(notice, () => Commit((d, token) => metadataSources.RemoveAsync(d, layer.Source, token)), cancel.Token), "RemoveSource:" + layer.Source)));
            }
        }
        var read = ActionButton("读取预览", () => RunP1Async(notice, async () =>
        {
            apply.IsEnabled = false; preview = null; fields.Children.Clear(); previewText.Text = "";
            var source = provider.OptionIndex == 0 ? "bangumi" : "vndb"; var number = DirectMetadataIdentity.Normalize(source, identifier.Text);
            var fetched = await metadataSources.PreviewAsync(source, number, browsingPolicy.Capture().ShowNsfw, cancel.Token);
            if (cancel.IsCancellationRequested || source != (provider.OptionIndex == 0 ? "bangumi" : "vndb") || number != DirectMetadataIdentity.Normalize(source, identifier.Text)) return;
            preview = fetched; previewProvider = source; previewId = number;
            previewText.Text = $"{fetched.Title}\n{fetched.OriginalTitle}\n发行 {fetched.ReleaseDate ?? "未知"} · {string.Join(" / ", fetched.Developers)}\n\n{fetched.Description[..Math.Min(1000, fetched.Description.Length)]}";
            foreach (var field in LibraryExtras.MetadataFields) fields.Children.Add(new CheckBox { Content = FieldName(field), Tag = field, IsChecked = field != "cover" && field != "characters" });
            Views.InteractionMotion.RevealContent(previewText, .72f);
            Views.InteractionMotion.RevealContent(fields, .72f);
            apply.IsEnabled = true; notice.Text = "请核对作品、章节与版本后应用。后应用的替换字段优先，可逐个撤回资料源。";
        }, cancel.Token), "PreviewMetadataSource");
        metadata.Children.Add(provider); metadata.Children.Add(identifier); metadata.Children.Add(read); metadata.Children.Add(previewText); metadata.Children.Add(fields); metadata.Children.Add(fill); metadata.Children.Add(apply); metadata.Children.Add(layers); RefreshLayers();
        localPreview?.SetFileManagement(guides);
        workspace.AddPage("local", "本地攻略", localPreview is null ? guides : localPreview, scroll: localPreview is null);
        if (walkthroughSessions is { } readingCompanion && notePreview is not null)
        {
            async Task RefreshNotes()
            {
                var selected = await readingCompanion.FindLocalFilesAsync(id, cancel.Token); notes.Children.Clear();
                hasNotes = !selected.Notes.IsEmpty;
                notes.Children.Add(ActionButton("添加说明／注释文件", () => RunP1Async(notice, async () =>
                { if (await PickReadingFile() is { } path) { await resources.ValidateGuideAsync(path, cancel.Token); await readingCompanion.ConfigureNotesAsync(id, selected.Notes.Select(f => f.Path).Append(path)); await RefreshNotes(); } }, cancel.Token), "AddLocalNote"));
                var manage = Panel();
                foreach (var file in selected.Notes)
                    manage.Children.Add(Panel(Label(file.Name), ActionButton("移除说明链接", () => RunP1Async(notice, async () => { await readingCompanion.ConfigureNotesAsync(id, selected.Notes.Where(f => f.Path != file.Path).Select(f => f.Path)); await RefreshNotes(); }, cancel.Token))));
                if (selected.Notes.Length > 0) notes.Children.Add(manage);
                await notePreview.SetFilesAsync(selected.Notes, load: workspace.SelectedKey == "notes");
            }
            notePreview.SetFileManagement(notes);
            await RefreshNotes(); workspace.AddPage("notes", "说明文件", notePreview, scroll: false);
        }
        workspace.AddPage("metadata", "补充资料", metadata);
        if (showAssistant && updateAssistantStatus is not null) workspace.Select("overlay");
        else if (networkGuide is not null) workspace.Select("network");
        var content = new Grid { RowSpacing = 10 };
        content.RowDefinitions.Add(new() { Height = GridLength.Auto }); content.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) }); content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var heading = new Grid { ColumnSpacing = 12, Margin = new Thickness(24, 9, 9, 0) };
        heading.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = new TextBlock { Text = details.Entry.Name, FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(title, details.Entry.Name); AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        var dismiss = new Button { Content = new FontIcon { Glyph = "\uE8BB", FontSize = 12 }, Width = 32, Height = 32, Padding = new Thickness(8),
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SubtleButtonStyle"], VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetName(dismiss, "关闭游戏工具"); AutomationProperties.SetAutomationId(dismiss, "CloseGameTools"); ToolTipService.SetToolTip(dismiss, "关闭 · Esc");
        heading.Children.Add(title); Grid.SetColumn(dismiss, 1); heading.Children.Add(dismiss);
        workspace.Margin = new Thickness(24, 0, 24, 14);
        notice.Margin = new Thickness(24, 0, 24, 12);
        content.Children.Add(heading); Grid.SetRow(workspace, 1); content.Children.Add(workspace); Grid.SetRow(notice, 2); content.Children.Add(notice);
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
            TitleTemplate = null, Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(dialog, details.Entry.Name + " · 游戏工具"); dismiss.Click += (_, _) => dialog.Hide();
        dialog.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Escape) return;
            args.Handled = true;
            dialog.Hide();
        };
        dialog.Resources["ContentDialogMaxWidth"] = 1060d;
        // The title is already inside our finite reading grid. The stock empty
        // title still reserves a text line and margin above ContentScrollViewer's
        // clipped viewport, hiding the final step even at its own scroll limit.
        dialog.Resources["ContentDialogTitleMargin"] = new Thickness(0);
        dialog.Resources["ContentDialogPadding"] = new Thickness(0);
        void Fit()
        {
            content.Width = Math.Max(0, Math.Min(1040, Navigation.ActualWidth - 32));
            content.Height = Math.Max(0, Math.Min(740, Navigation.ActualHeight - 28));
        }
        Fit();
        void OnDialogViewportChanged(object sender, SizeChangedEventArgs args) => Fit();
        DialogLayer.SizeChanged += OnDialogViewportChanged;
        p1Dialog = dialog; dialog.Closing += (_, _) => cancel.Cancel();
        refreshGuideToolsStatus = updateAssistantStatus;
        refreshGuideToolsStatus?.Invoke();
        dialog.Opened += async (_, _) =>
        {
            dismiss.Focus(FocusState.Programmatic);
            if (networkGuide is not null) await networkGuide.PrepareAsync();
        };
        try { await dialog.ShowInShellAsync(); }
        finally
        {
            DialogLayer.SizeChanged -= OnDialogViewportChanged;
            p1Dialog = null;
            refreshGuideToolsStatus = null;
        }
        if (openAssistantSettings && !p1Stopping)
        {
            await Navigate(WorkspacePage.Settings);
            if (ViewModel.Page == WorkspacePage.Settings) settingsPage.RevealGameAssistant();
        }
    }
    private static string FieldName(string field) => field switch { "description" => "简介", "releaseDate" => "发行日期", "developers" => "制作公司", "tags" => "标签", "ratings" => "来源评分", "characters" => "角色", "cover" => "封面", _ => field };
}
