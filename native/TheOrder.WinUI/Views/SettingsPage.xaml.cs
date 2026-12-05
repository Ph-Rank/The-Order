using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TheOrder.Application;
using TheOrder.Presentation;
using System.ComponentModel;

namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage : Page
{
    public Func<Task>? OpenLibrarySources { get; set; }
    public Func<bool, Task>? ChangePlaygroundVisibility { get; set; }
    internal void ShowPlaygroundVisibility(bool visible, string? notice = null)
    {
        PlaygroundEntryChoice.IsChecked = visible;
        PlaygroundEntryNotice.Text = notice ?? "";
        PlaygroundEntryNotice.Visibility = VisibleText(notice);
    }
    private async void OnPlaygroundEntry(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (ChangePlaygroundVisibility is not { } change) return;
        PlaygroundEntryChoice.IsEnabled = false;
        try { await change(PlaygroundEntryChoice.IsChecked == true); }
        finally { PlaygroundEntryChoice.IsEnabled = true; }
    }
    private async void OnLibrarySources(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) { try { if (OpenLibrarySources is not null) await OpenLibrarySources(); } catch { ViewModel.ReportUnexpected(); } }
    public WorkspaceViewModel ViewModel { get; }
    public OnlineViewModel Online { get; }
    public RecognitionViewModel Recognition { get; }
    public CatalogBrowseSettings Browsing { get; }
    public LanguageSettings Languages { get; }
    public ContentLanguageSettings ContentLanguages { get; }
    public GlobalLaunchSettings LaunchDefaults { get; }
    public Func<Task<string?>>? ChooseLaunchHelper { get; set; }
    public AppUpdateViewModel Updates { get; }
    public NextMoeSettingsViewModel NextMoe { get; }
    public LibraryBackupViewModel Backups { get; }
    public LibraryMigrationViewModel Migration { get; }
    public BangumiSettingsViewModel Bangumi { get; }
    public VndbSettingsViewModel Vndb { get; }
    public Func<VerifiedAppUpdate, Task<bool>>? InstallUpdate { get; set; }
    public string AppVersion => "The Order " + AppReleaseIdentity.Version;
    private bool editingCredential;
    private bool synchronizing;
    private bool synchronizingUpdateChannel;
    public Func<Task>? CredentialSaved { get; set; }
    public Func<MaterialMode, Task>? ChangeMaterialMode { get; set; }
    // MainWindow owns persisted intent; system policy owns effective state.
    internal void ShowMaterialState(MaterialMode mode, bool readOnly, string? notice)
    {
        synchronizing = true;
        MaterialChoice.OptionIndex = mode == MaterialMode.Opaque ? (int)MaterialMode.Standard : (int)mode;
        synchronizing = false;
        MaterialChoice.IsEnabled = !readOnly;
        MaterialError.Text = notice ?? "";
        MaterialError.Visibility = string.IsNullOrEmpty(notice) ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    }
    internal void SetMaterialSaving(bool saving) => MaterialChoice.IsEnabled = !saving;
    private async void OnMaterialMode(object sender, SelectionChangedEventArgs e)
    {
        if (synchronizing || MaterialChoice.OptionIndex < 0) return;
        if (ChangeMaterialMode is { } change) await change((MaterialMode)MaterialChoice.OptionIndex);
    }
    public SettingsPage(WorkspaceViewModel viewModel, OnlineViewModel online, RecognitionViewModel recognition, CatalogBrowseSettings browsing, LanguageSettings languages, ContentLanguageSettings contentLanguages, AppUpdateViewModel updates, NextMoeSettingsViewModel nextMoe, LibraryBackupViewModel backups, BangumiSettingsViewModel bangumi, VndbSettingsViewModel vndb, GlobalLaunchSettings launchDefaults, LibraryMigrationViewModel migration)
    {
        ViewModel = viewModel; Online = online; Recognition = recognition; Browsing = browsing; Languages = languages; ContentLanguages = contentLanguages; Updates = updates; NextMoe = nextMoe; Backups = backups; Bangumi = bangumi; Vndb = vndb; LaunchDefaults = launchDefaults; Migration = migration; InitializeComponent();
        categories = [
            new(AppearanceCategory, AppearancePanel), new(LaunchCategory, LaunchPanel),
            new(LibraryCategory, LibraryPanel), new(SourcesCategory, SourcesPanel),
            new(BackupCategory, BackupPanel), new(UpdatesCategory, UpdatesPanel),
            new(HelpCategory, HelpPanel)
        ];
        Loaded += OnSettingsLoaded;
        Unloaded += OnSettingsUnloaded;
    }

    private async void OnSettingsLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        Migration.PropertyChanged += OnMigrationState;
        ViewModel.PropertyChanged += OnMigrationState;
        Backups.PropertyChanged += OnBackupState;
        NextMoe.PropertyChanged += OnNextMoeState;
        Updates.PropertyChanged += OnUpdateState;
        Languages.PropertyChanged += OnLanguageState;
        ContentLanguages.PropertyChanged += OnContentLanguageState;
        Online.PropertyChanged += OnCredentialState;
        ViewModel.PropertyChanged += OnState;
        Browsing.PropertyChanged += OnBrowseState;

        SynchronizeMigration();
        Bangumi.RefreshState();
        SynchronizeBackups();
        SynchronizeNextMoe();
        SynchronizeUpdate();
        SynchronizeLanguage();
        SynchronizeContentLanguage();
        var credential = Online.CheckCredentialAsync();
        Synchronize();
        SynchronizeBrowsing();
        await credential;
        if (IsLoaded) SynchronizeCredential();
    }

    private void OnSettingsUnloaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        Migration.PropertyChanged -= OnMigrationState;
        ViewModel.PropertyChanged -= OnMigrationState;
        Backups.PropertyChanged -= OnBackupState;
        NextMoe.PropertyChanged -= OnNextMoeState;
        Updates.PropertyChanged -= OnUpdateState;
        Languages.PropertyChanged -= OnLanguageState;
        ContentLanguages.PropertyChanged -= OnContentLanguageState;
        Online.PropertyChanged -= OnCredentialState;
        ViewModel.PropertyChanged -= OnState;
        Browsing.PropertyChanged -= OnBrowseState;

        CancelMigrationDialog();
        Migration.Clear();
        Bangumi.Cancel();
        CloseTokenEditor(BangumiEditor, BangumiToken);
        Vndb.Cancel();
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
        // Notify publishes the complete state together, including progress and channel changes.
        if (e.PropertyName != nameof(Updates.Message)) return;
        var wasVisible = UpdateHighlights.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
        SynchronizeUpdate();
        if (!wasVisible && Updates.HasUpdate)
        {
            InteractionMotion.RevealContent(UpdateHighlights, .7f);
            if (Updates.Notes.Length > 0) InteractionMotion.RevealContent(UpdateNotes, .7f);
        }
    }
    private void SynchronizeUpdate()
    {
        synchronizingUpdateChannel = true;
        UpdateChannelChoice.OptionIndex = (int)Updates.SelectedChannel;
        synchronizingUpdateChannel = false;
        var visible = Microsoft.UI.Xaml.Visibility.Visible; var collapsed = Microsoft.UI.Xaml.Visibility.Collapsed;
        UpdateNotes.Visibility = Updates.HasUpdate && Updates.Notes.Length != 0 ? visible : collapsed;
        UpdateHighlights.Visibility = Updates.HasUpdate ? visible : collapsed;
        InstallUpdateButton.Visibility = Updates.HasUpdate ? visible : collapsed;
        UpdateInstallNotice.Visibility = Updates.HasUpdate ? visible : collapsed;
        UpdateProgress.Visibility = Updates.IsBusy ? visible : collapsed;
        CancelUpdateButton.Visibility = Updates.CanCancel ? visible : collapsed;
    }
    private async void OnCheckUpdate(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => await Updates.CheckAsync();
    internal Func<Task>? OpenFeedback { get; set; }
    private async void OnOpenFeedback(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (OpenFeedback is { } open) await open();
    }
    private async void OnUpdateChannel(object sender, SelectionChangedEventArgs e)
    { if (!synchronizingUpdateChannel && UpdateChannelChoice.OptionIndex >= 0) await Updates.ChangeChannelAsync((AppUpdateChannel)UpdateChannelChoice.OptionIndex); }
    private async void OnInstallUpdate(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (InstallUpdate is not { } install || !Updates.CanInstall) return;
        if (Updates.IsChannelChange)
        {
            var dialog = new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = Updates.InstallText,
                Content = "将切换到 " + Updates.Latest!.Version + "。退出保存后会先备份当前资料，再替换程序。当前书架、游玩记录和个人资料保留。正式版可能不提供 Beta 的跨媒体与辅助启动功能，但其资料和配置会保留。",
                PrimaryButtonText = "确认切换", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowInShellAsync() != ContentDialogResult.Primary) return;
        }
        await Updates.InstallAsync(install);
    }
    private void OnCancelUpdate(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => Updates.Cancel();
    internal void ChooseUpdateChannelTest(int index) => UpdateChannelChoice.OptionIndex = index;
    private void OnBrowseState(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(Browsing.CanChange)) SynchronizeBrowsing(); }
    private void OnLanguageState(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(Languages.CanChange)) SynchronizeLanguage(); }
    private void OnContentLanguageState(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(ContentLanguages.Preference)) SynchronizeContentLanguage(); }
    private void SynchronizeContentLanguage()
    {
        synchronizing = true;
        ContentLanguageChoice.OptionIndex = Array.IndexOf(ContentLanguage.Choices, ContentLanguages.Preference.Preferred);
        ContentFallbackChoice.OptionIndex = Array.IndexOf(ContentLanguage.Choices, ContentLanguages.Preference.Fallback);
        synchronizing = false;
    }
    private async void OnContentLanguage(object sender, SelectionChangedEventArgs e)
    {
        if (!synchronizing && ContentLanguageChoice.OptionIndex >= 0 && ContentFallbackChoice.OptionIndex >= 0)
            await ContentLanguages.ChangeAsync(new(ContentLanguage.Choices[ContentLanguageChoice.OptionIndex], ContentLanguage.Choices[ContentFallbackChoice.OptionIndex]));
    }
    private void SynchronizeLanguage() { synchronizing = true; LanguageOptions.Visibility = Languages.SelectionAvailable ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed; LanguageChoice.OptionIndex = Array.IndexOf(UiText.Choices, Languages.Selected); LanguageChoice.IsEnabled = Languages.CanChange; synchronizing = false; }
    private async void OnLanguage(object sender, SelectionChangedEventArgs e) { if (!synchronizing && LanguageChoice.OptionIndex >= 0) await Languages.ChangeAsync(UiText.Choices[LanguageChoice.OptionIndex]); }
    private void SynchronizeBrowsing() { synchronizing = true; NsfwSwitch.IsOn = Browsing.ShowNsfw; NsfwSwitch.IsEnabled = Browsing.CanChange; synchronizing = false; }
    private async void OnNsfw(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) { if (!synchronizing) await Browsing.ChangeAsync(NsfwSwitch.IsOn); }
    private async void OnSaveCredential(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        var secret = ApiCredential.Password;
        if (await Online.SaveCredentialAsync(secret))
        {
            if (ApiCredential.Password == secret) { ApiCredential.Password = ""; editingCredential = false; SynchronizeCredential(); }
            if (CredentialSaved is { } saved) await saved();
            await NextMoe.InitializeAsync();
        }
    }
    private void OnCredentialState(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(OnlineViewModel.HasCredential)) SynchronizeCredential(); }
    private void SynchronizeCredential()
    {
        CredentialEditor.Visibility = !Online.HasCredential || editingCredential ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        ChangeCredentialButton.Visibility = Online.HasCredential && !editingCredential ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        RemoveCredentialButton.Visibility = Online.HasCredential ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        CancelCredentialButton.Visibility = Online.HasCredential ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        ResizeSettingsControls();
    }
    private void OnChangeCredential(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) { editingCredential = true; SynchronizeCredential(); ApiCredential.Focus(Microsoft.UI.Xaml.FocusState.Programmatic); }
    private void OnCancelCredential(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) { ApiCredential.Password = ""; editingCredential = false; SynchronizeCredential(); ChangeCredentialButton.Focus(Microsoft.UI.Xaml.FocusState.Programmatic); }
    private async void OnMissing(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => await Recognition.StartUnidentifiedAsync(retryPending: true);
    private void OnCancelRecognition(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => Recognition.CancelAll();
    private async void OnClearCredential(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) { ApiCredential.Password = ""; await Online.ClearCredentialAsync(); await NextMoe.InitializeAsync(); }
    private async void OnTestConnection(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => await Online.TestConnectionAsync();
    private void OnState(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(ViewModel.Theme)) Synchronize(); }
    private void Synchronize() { synchronizing = true; ThemeChoice.OptionIndex = (int)ViewModel.Theme; synchronizing = false; }
    private async void OnAppearance(object sender, SelectionChangedEventArgs e)
    {
        if (synchronizing || ThemeChoice.OptionIndex < 0) return;
        await ViewModel.ChangeAppearanceAsync((NativeTheme)ThemeChoice.OptionIndex, ViewModel.Layout);
    }
    private void OnSettingsDisclosureExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        ResizeSettingsControls();
        DispatcherQueue.TryEnqueue(ResizeSettingsControls);
    }
    private void OnSettingsSectionSizeChanged(object sender, Microsoft.UI.Xaml.SizeChangedEventArgs e) => ResizeSettingsControls();
    private void OnSettingsControlLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => ResizeSettingsControls();
    private void OnSettingsSizeChanged(object sender, Microsoft.UI.Xaml.SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 520;
        double side = narrow ? 16 : 24;
        // The detail heading and its scrollable controls share the same column.
        double available = Math.Max(0, e.NewSize.Width - 12);
        SettingsOverviewColumn.Width = Math.Min(SettingsOverviewColumn.MaxWidth, available);
        SettingsColumn.Width = Math.Min(SettingsColumn.MaxWidth, available);
        HelpPanel.Width = Math.Min(HelpPanel.MaxWidth, available);
        ResizeDetailHeading();
        SettingsOverviewColumn.Padding = new Microsoft.UI.Xaml.Thickness(side, 0, side, 32);
        SettingsColumn.Padding = new Microsoft.UI.Xaml.Thickness(side, 8, side, 32);
        bool stackVersion = available < 460;
        Grid.SetRow(SettingsVersion, stackVersion ? 1 : 0);
        Grid.SetColumn(SettingsVersion, stackVersion ? 0 : 1);
        Grid.SetColumnSpan(SettingsVersion, stackVersion ? 2 : 1);
        SettingsVersion.Margin = new Microsoft.UI.Xaml.Thickness(0, stackVersion ? 4 : 0, 0, 0);
        ResizeSettingsControls();
    }
    private void ResizeSettingsControls()
    {
        var columnWidth = !double.IsNaN(SettingsColumn.Width) && SettingsColumn.Width > 0
            ? SettingsColumn.Width
            : SettingsColumn.ActualWidth > 0
                ? SettingsColumn.ActualWidth
                : SettingsRoot.ActualWidth > 0
                    ? Math.Min(SettingsColumn.MaxWidth, SettingsRoot.ActualWidth - 12)
                    : 0;
        if (columnWidth <= 0) return;
        foreach (var control in SettingsControls().Distinct())
        {
            if (Grid.GetColumn(control) == 1) continue;
            var width = Math.Min(control.MaxWidth, Math.Max(0, columnWidth - HorizontalInset(control, SettingsColumn)));
            if (double.IsNaN(control.Width) || Math.Abs(control.Width - width) > .1)
                control.Width = width;
        }
    }
    private IEnumerable<Microsoft.UI.Xaml.FrameworkElement> SettingsControls()
    {
        foreach (var control in Descendants(SettingsColumn))
            if (control is SelectedFirstComboBox or PasswordBox) yield return control;
        yield return ApiCredential;
        yield return BangumiToken;
    }
    private double HorizontalInset(Microsoft.UI.Xaml.DependencyObject control, Microsoft.UI.Xaml.DependencyObject root)
    {
        double inset = 0;
        for (var current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(control); current is not null; )
        {
            if (current is Microsoft.UI.Xaml.FrameworkElement fe) inset += fe.Margin.Left + fe.Margin.Right;
            if (current is Border b) inset += b.Padding.Left + b.Padding.Right + b.BorderThickness.Left + b.BorderThickness.Right;
            else if (current is StackPanel sp) inset += sp.Padding.Left + sp.Padding.Right;
            else if (current is Grid g) inset += g.Padding.Left + g.Padding.Right + g.BorderThickness.Left + g.BorderThickness.Right;
            if (ReferenceEquals(current, root)) break;
            var parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current);
            if (parent is null && SettingsExpanders.FirstOrDefault(e => ReferenceEquals(current, e.Content)) is { } expander)
            {
                var expanderPadding = expander.Padding.Left + expander.Padding.Right;
                var expanderBorder = expander.BorderThickness.Left + expander.BorderThickness.Right;
                inset += (expanderPadding > 0 ? expanderPadding : 32) + (expanderBorder > 0 ? expanderBorder : 2);
                parent = expander;
            }
            current = parent;
        }
        return inset;
    }
    private static bool IsVisible(Microsoft.UI.Xaml.DependencyObject control)
    { if (control is Microsoft.UI.Xaml.FrameworkElement { IsLoaded: false }) return false;
      for (var current = control; current is not null; current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
        if (current is Microsoft.UI.Xaml.FrameworkElement { Visibility: Microsoft.UI.Xaml.Visibility.Collapsed }) return false; return true; }
    private static IEnumerable<Microsoft.UI.Xaml.FrameworkElement> Descendants(Microsoft.UI.Xaml.DependencyObject root)
    {
        for (int index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); index++)
        { var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, index); if (child is Microsoft.UI.Xaml.FrameworkElement element) yield return element;
            foreach (var descendant in Descendants(child)) yield return descendant; }
    }
    public Microsoft.UI.Xaml.Visibility Visible(bool value) => value ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility VisibleText(string? message) => Visible(!string.IsNullOrWhiteSpace(message));
    public string OperationalMessage(string message) => message.Contains("SFW / NSFW", StringComparison.Ordinal) ? "" : message;
    public Microsoft.UI.Xaml.Visibility VisibleOperationalMessage(string message) => VisibleText(OperationalMessage(message));
    public Microsoft.UI.Xaml.Visibility VisibleConnectionMessage(string message)
        => message == UiText.Get("尚未测试连接。") ? Microsoft.UI.Xaml.Visibility.Collapsed : VisibleText(message);
    internal object LayoutEvidence()
    {
        Microsoft.UI.Xaml.FrameworkElement column = currentCategory is null ? SettingsOverviewColumn : SettingsColumn;
        return new
        {
            active = IsLoaded,
            category = currentCategory?.Entry.Name,
            title = currentCategory is null ? UiText.Get("设置") : SettingsCategoryTitle.Text,
            groups = SettingsCategories.Children.Count,
            columnWidth = column.ActualWidth,
            rootWidth = SettingsRoot.ActualWidth,
            versionRow = Grid.GetRow(SettingsVersion),
            entries = categories.Select(category =>
            {
                var entry = category.Entry;
                var origin = entry.TransformToVisual(SettingsCategories).TransformPoint(new Windows.Foundation.Point());
                return new { entry.Name, visible = IsVisible(entry), x = origin.X, y = origin.Y,
                    width = entry.ActualWidth, height = entry.ActualHeight };
            }).ToArray(),
            actionCaptions = Descendants(column).OfType<Button>().Where(IsVisible)
                .Select(button => button.Content as string).Where(caption => caption is not null).ToArray(),
            controls = Descendants(SettingsColumn).Where(element => element is SelectedFirstComboBox or PasswordBox).Select(control =>
            {
                var point = control.TransformToVisual(SettingsColumn).TransformPoint(new Windows.Foundation.Point());
                return new { control.Name, visible = IsLoaded && IsVisible(control), alignment = control.HorizontalAlignment.ToString(),
                    x = point.X, width = control.ActualWidth, fits = point.X + control.ActualWidth <= SettingsColumn.ActualWidth + .5 };
            }).ToArray(),
            headings = Descendants(column).OfType<TextBlock>().Where(text => text.Text.Length > 0 && IsVisible(text))
                .Select(text => text.Text).ToArray()
        };
    }
}
