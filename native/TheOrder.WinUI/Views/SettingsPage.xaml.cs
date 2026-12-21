using TheOrder.Presentation;
using System.ComponentModel;

namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage : Page
{
    internal void ShowPlaygroundVisibility(bool visible, string? notice = null)
    {
        synchronizing = true;
        PlaygroundEntryChoice.IsOn = visible;
        synchronizing = false;
        PlaygroundEntryNotice.Text = notice ?? "";
        PlaygroundEntryNotice.Visibility = VisibilityFor.Text(notice);
    }

    private async void OnPlaygroundEntry(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (synchronizing || !IsLoaded) return;
        PlaygroundEntryChoice.IsEnabled = false;
        try
        {
            await shell.Playground.SetVisibleAsync(PlaygroundEntryChoice.IsOn);
        }
        finally
        {
            PlaygroundEntryChoice.IsEnabled = true;
        }
    }

    private async void OnLibrarySources(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) =>
        await shell.RunPageActionAsync(shell.Folders.OpenSourcesAsync);

    public WorkspaceViewModel ViewModel { get; }
    public OnlineViewModel Online { get; }
    public RecognitionViewModel Recognition { get; }
    internal WindowSettings Settings => shell.Settings;
    public LibraryMigrationViewModel Migration { get; }
    public string AppVersion => "The Order " + AppReleaseIdentity.Version;
    private bool editingCredential;
    private bool synchronizing;

    // MainWindow owns persisted intent; system policy owns effective state.
    internal void ShowMaterialState(MaterialMode mode, bool readOnly, string? notice)
    {
        synchronizing = true;
        MaterialChoice.OptionIndex = (int)mode;
        synchronizing = false;
        MaterialChoice.IsEnabled = !readOnly;
        MaterialError.Text = notice ?? "";
        MaterialError.Visibility = string.IsNullOrEmpty(notice)
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;
    }

    internal void SetMaterialSaving(bool saving) => MaterialChoice.IsEnabled = !saving;

    private async void OnMaterialMode(object sender, SelectionChangedEventArgs e)
    {
        if (synchronizing || MaterialChoice.OptionIndex < 0) return;
        await shell.SetMaterialModeAsync((MaterialMode)MaterialChoice.OptionIndex);
    }

    private readonly MainWindow shell;
    private readonly OfflineLibraryClient library;
    private readonly Func<XamlRoot, FeedbackDialog> createFeedback;
    private readonly TheOrder.Platform.Windows.WindowsLibraryBackupStore backups;
    private readonly LibraryMigrationService migration;

    internal SettingsPage(MainWindow shell, OnlineViewModel online, RecognitionViewModel recognition,
        LibraryMigrationService migration, TheOrder.Platform.Windows.WindowsLibraryBackupStore backups,
        TheOrder.Platform.Windows.ImageCacheStorage cache, TheOrder.Platform.Windows.WindowsWalkthroughSessions guides,
        OfflineLibraryClient library, Func<XamlRoot, FeedbackDialog> createFeedback)
    {
        this.shell = shell;
        this.library = library;
        this.createFeedback = createFeedback;
        this.backups = backups;
        this.migration = migration;
        ViewModel = shell.ViewModel;
        Online = online;
        Recognition = recognition;
        Migration = new(migration);
        this.guides = guides;
        imageCacheStorage = cache;
        InitializeComponent();
        ShowCloseAction(Settings.ExitOnClose.HasValue ? "" : "无法读取关闭设置，已使用默认行为。");
        CloseActionChoice.IsEnabled = Settings.ExitOnClose.HasValue;
        categories = [
            new(AppearanceCategory, AppearancePanel), new(LaunchCategory, LaunchPanel),
            new(LibraryCategory, LibraryPanel), new(SourcesCategory, SourcesPanel),
            new(BackupCategory, BackupPanel), new(UpdatesCategory, UpdatesPanel),
            new(HelpCategory, HelpPanel)
        ];
        foreach (var (entry, _) in categories)
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(entry, ((SettingsTile)entry.Content).Title);
        Loaded += OnSettingsLoaded;
        Unloaded += OnSettingsUnloaded;
    }

    private async void OnSettingsLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        Migration.PropertyChanged += OnMigrationState;
        ViewModel.PropertyChanged += OnMigrationState;
        Settings.NextMoe.PropertyChanged += OnNextMoeState;
        Settings.Updates.PropertyChanged += OnUpdateState;
        Online.PropertyChanged += OnCredentialState;

        SynchronizeMigration();
        Settings.Bangumi.RefreshState();
        SynchronizeNextMoe();
        UpdateHighlights.Visibility = VisibilityFor.When(Settings.Updates.HasUpdate);
        await Online.CheckCredentialAsync();
        if (IsLoaded) SynchronizeCredential();
    }

    private void OnSettingsUnloaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        Migration.PropertyChanged -= OnMigrationState;
        ViewModel.PropertyChanged -= OnMigrationState;
        Settings.NextMoe.PropertyChanged -= OnNextMoeState;
        Settings.Updates.PropertyChanged -= OnUpdateState;
        Online.PropertyChanged -= OnCredentialState;

        CancelTransfer();
        Migration.Clear();
        Settings.Bangumi.Cancel();
        CloseTokenEditor(BangumiEditor, BangumiToken);
        Settings.Vndb.Cancel();
        CloseTokenEditor(VndbEditor, VndbToken);
        ApiCredential.Password = "";
        editingCredential = false;
    }

    private static void CloseTokenEditor(FrameworkElement editor, PasswordBox entry)
    {
        entry.Password = "";
        editor.Visibility = Visibility.Collapsed;
    }

    private void OnUpdateState(object? sender, PropertyChangedEventArgs e)
    {
        var wasVisible = UpdateHighlights.Visibility == Visibility.Visible;
        UpdateHighlights.Visibility = VisibilityFor.When(Settings.Updates.HasUpdate);
        if (!wasVisible && Settings.Updates.HasUpdate)
        {
            InteractionMotion.RevealContent(UpdateHighlights, .7f);
            if (Settings.Updates.Notes.Length > 0) InteractionMotion.RevealContent(UpdateNotes, .7f);
        }
    }

    private async void OnCheckUpdate(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) =>
        await Settings.Updates.CheckAsync();

    private async void OnOpenFeedback(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (shell.CommandsBlocked || shell.ActiveDialog is not null || shell.DialogOwner.XamlRoot is not { } root) return;
        try
        {
            var dialog = createFeedback(root);
            dialog.RequestedTheme = shell.DialogOwner.ActualTheme;
            await dialog.ShowInShellAsync();
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
            ViewModel.ReportUnexpected();
        }
    }

    private async void OnUpdateChannel(object sender, SelectionChangedEventArgs e)
    {
        var selected = UpdateChannelChoice.OptionIndex;
        if (selected >= 0 && selected != (int)Settings.Updates.SelectedChannel)
            await Settings.Updates.ChangeChannelAsync((AppUpdateChannel)selected);
    }

    private async void OnInstallUpdate(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (!Settings.Updates.CanInstall) return;
        if (Settings.Updates.IsChannelChange)
        {
            var dialog = this.Confirmation(Settings.Updates.InstallText,
                "将切换到 " + Settings.Updates.Latest!.Version +
                    "。退出保存后会先备份当前资料，再替换程序。当前书架、游玩记录和个人资料保留。正式版可能不提供 Beta 的跨媒体与辅助启动功能，但其资料和配置会保留。",
                "确认切换");
            if (await dialog.ShowInShellAsync() != ContentDialogResult.Primary) return;
        }
        await Settings.Updates.InstallAsync(package => App.Instance?.RequestUpgradeAsync(package) ??
            Task.FromResult(false));
    }

    private void OnCancelUpdate(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => Settings.Updates.Cancel();

    private int ThemeIndex(NativeTheme theme) => (int)theme;
    private int ChannelIndex(AppUpdateChannel channel) => (int)channel;
    private int LanguageIndex(string value) => Array.IndexOf(UiText.Choices, value);
    private int ContentIndex(string value) => Array.IndexOf(ContentLanguage.Choices, value);

    private async void OnContentLanguage(object sender, SelectionChangedEventArgs e)
    {
        // A binding may update both controls in sequence. Change only the field
        // that raised the event, never read a stale selection from the other one.
        var index = ((SelectedFirstComboBox)sender).OptionIndex;
        if (index < 0) return;
        var value = ContentLanguage.Choices[index];
        var current = Settings.ContentLanguages.Preference;
        await Settings.ContentLanguages.ChangeAsync(ReferenceEquals(sender, ContentLanguageChoice)
            ? current with { Preferred = value } : current with { Fallback = value });
    }

    private async void OnLanguage(object sender, SelectionChangedEventArgs e)
    {
        if (LanguageChoice.OptionIndex >= 0)
            await Settings.Languages.ChangeAsync(UiText.Choices[LanguageChoice.OptionIndex]);
    }

    private async void OnNsfw(object sender, RoutedEventArgs e) => await Settings.Browsing.ChangeAsync(NsfwSwitch.IsOn);

    private async void OnSaveCredential(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        var secret = ApiCredential.Password;
        if (await Online.SaveCredentialAsync(secret))
        {
            if (ApiCredential.Password == secret)
            {
                ApiCredential.Password = "";
                editingCredential = false;
                SynchronizeCredential();
            }
            shell.OnCredentialSaved();
            await Settings.NextMoe.InitializeAsync();
        }
    }

    private void OnCredentialState(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OnlineViewModel.HasCredential)) SynchronizeCredential();
    }

    private void SynchronizeCredential()
    {
        CredentialEditor.Visibility = !Online.HasCredential || editingCredential
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;
        ChangeCredentialButton.Visibility = Online.HasCredential && !editingCredential
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;
        RemoveCredentialButton.Visibility = Online.HasCredential
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;
        CancelCredentialButton.Visibility = Online.HasCredential
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    private void OnChangeCredential(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        editingCredential = true;
        SynchronizeCredential();
        ApiCredential.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
    }

    private void OnCancelCredential(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        ApiCredential.Password = "";
        editingCredential = false;
        SynchronizeCredential();
        ChangeCredentialButton.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
    }

    private async void OnMissing(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) =>
        await Recognition.StartUnidentifiedAsync(retryPending: true);

    private void OnCancelRecognition(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => Recognition.CancelAll();

    private async void OnClearCredential(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        ApiCredential.Password = "";
        await Online.ClearCredentialAsync();
        await Settings.NextMoe.InitializeAsync();
    }

    private async void OnTestConnection(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) =>
        await Online.TestConnectionAsync();

    private async void OnAppearance(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeChoice.SelectedIndex < 0 || ThemeChoice.SelectedIndex == (int)ViewModel.Theme) return;
        await ViewModel.ChangeAppearanceAsync((NativeTheme)ThemeChoice.SelectedIndex, ViewModel.Layout);
    }

    private void OnCredentialEditorSizeChanged(object sender, SizeChangedEventArgs e)
    {
        foreach (var field in ((StackPanel)sender).Children.OfType<PasswordBox>())
            field.Width = Math.Min(field.MaxWidth, e.NewSize.Width);
    }

    private void OnSettingsSizeChanged(object sender, Microsoft.UI.Xaml.SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 520;
        double side = narrow ? 16 : 32;
        // The detail heading and its scrollable controls share the same column.
        double available = e.NewSize.Width;
        SettingsOverviewColumn.Width = Math.Min(SettingsOverviewColumn.MaxWidth, available);
        SettingsColumn.Width = Math.Min(SettingsColumn.MaxWidth, available);
        HelpPanel.Width = Math.Min(HelpPanel.MaxWidth, available);
        ResizeDetailHeading();
        SettingsOverviewColumn.Padding = new Microsoft.UI.Xaml.Thickness(side, 0, side, 32);
        SettingsColumn.Padding = new Microsoft.UI.Xaml.Thickness(side, 8, side, 32);
        bool stackVersion = available < 460;
        ThemeChoice.StackTrailing(available < 600, spanBoth: true);
        Grid.SetColumn(LibrarySourcesButton, narrow ? 1 : 2);
        Grid.SetRow(LibrarySourcesButton, narrow ? 1 : 0);
        LibrarySourcesButton.Margin = new Thickness(0, narrow ? 8 : 0, 0, 0);
        SettingsVersion.StackTrailing(stackVersion, spanBoth: true);
        SettingsVersion.Margin = new Microsoft.UI.Xaml.Thickness(0, stackVersion ? 4 : 0, 0, 0);
    }

    public string OperationalMessage(string message) => message.Contains("SFW / NSFW", StringComparison.Ordinal)
        ? ""
        : message;

    public Microsoft.UI.Xaml.Visibility VisibleOperationalMessage(string message) =>
        VisibilityFor.Text(OperationalMessage(message));

    public Microsoft.UI.Xaml.Visibility VisibleConnectionMessage(string message)
        => message == UiText.Get("尚未测试连接。") ? Microsoft.UI.Xaml.Visibility.Collapsed : VisibilityFor.Text(message);
}
