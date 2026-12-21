using System.Collections.Immutable;
using System.ComponentModel;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class ImportPage : Page
{
    public FilesViewModel ViewModel { get; }
    public WorkspaceViewModel Workspace { get; }
    public RecognitionViewModel Recognition { get; }
    private readonly MainWindow shell;

    internal ImportPage(MainWindow shell, FilesViewModel viewModel, RecognitionViewModel recognition)
    {
        this.shell = shell;
        ViewModel = viewModel;
        Workspace = shell.ViewModel;
        Recognition = recognition;
        InitializeComponent();
        SynchronizeActions();
        Loaded += (_, _) =>
        {
            ViewModel.PropertyChanged += OnState;
            Workspace.PropertyChanged += OnState;
            SynchronizeActions();
        };
        Unloaded += (_, _) =>
        {
            ViewModel.PropertyChanged -= OnState;
            Workspace.PropertyChanged -= OnState;
        };
    }

    public Visibility GuideVisible(bool candidates, bool scanning, bool imported) =>
        VisibilityFor.When(!candidates && !scanning && !imported);

    private bool selectingAll;

    private void OnState(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.CanEdit) or nameof(FilesViewModel.SelectedImportCount))
            SynchronizeActions();
        if (e.PropertyName == nameof(FilesViewModel.Candidates) && ViewModel.Stage == ImportStage.Review &&
            ViewModel.HasCandidates)
            InteractionMotion.RevealContent(CandidateList);
    }

    private void SynchronizeActions()
    {
        if (CandidateList is null || ImportSelectedButton is null) return;
        var editable = Workspace.CanEdit;
        ImportSelectedButton.IsEnabled = editable && ViewModel.CanImportSelection;
        ImportSelectedButton.Content = ViewModel.SelectedImportCount > 0
            ? UiText.Format($"加入书架（{ViewModel.SelectedImportCount}）")
            : UiText.Get("加入书架");
        SelectAllButton.IsEnabled = editable && ViewModel.CanSelectImportItems;
        ClearSelectionButton.IsEnabled = editable && ViewModel.SelectedImportCount > 0;
        IgnoreSelectedButton.IsEnabled = editable && ViewModel.IsSourceDiscovery && ViewModel.SelectedImportCount > 0;
        IgnoreAllButton.IsEnabled = editable && ViewModel.IsSourceDiscovery && ViewModel.HasCandidates;
        SelectionSummary.Text = ViewModel.SelectedImportCount == 0
            ? UiText.Get("尚未选择游戏")
            : UiText.Format($"已选择 {ViewModel.SelectedImportCount} 个游戏");
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!selectingAll) PublishSelection();
    }

    private void PublishSelection() => ViewModel.SelectForImport(CandidateList.SelectedItems.OfType<ScanCandidate>());

    private async void OnChoose(object sender, RoutedEventArgs e) => await shell.RunPageActionAsync(async () =>
    {
        if (await shell.PickFolder() is { } path) await ViewModel.ScanAsync(path);
    });

    private async void OnLibrarySources(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(shell.Folders.OpenSourcesAsync);

    private async void OnLibrary(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => shell.Navigate(WorkspacePage.Library));

    private void OnCancel(object sender, RoutedEventArgs e) => ViewModel.CancelScan();

    private async void OnRetry(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => ViewModel.RetryScanAsync());

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        selectingAll = true;
        try
        {
            CandidateList.SelectedItems.Clear();
            foreach (var item in ViewModel.Candidates)
                if (item.Preflight.CanAttach) CandidateList.SelectedItems.Add(item);
        }
        finally
        {
            selectingAll = false;
            PublishSelection();
        }
    }

    private void OnClearSelection(object sender, RoutedEventArgs e) => CandidateList.SelectedItems.Clear();

    private async void OnIgnoreSelected(object sender, RoutedEventArgs e) =>
        await IgnoreAsync(ViewModel.SelectedImportCandidates);

    private async void OnIgnoreAll(object sender, RoutedEventArgs e) => await IgnoreAsync([.. ViewModel.Candidates]);

    private Task IgnoreAsync(ImmutableArray<ScanCandidate> selected) => shell.RunPageActionAsync(async () =>
    {
        if (ViewModel.IsSourceDiscovery && !selected.IsEmpty)
            await shell.Folders.IgnoreDiscoveredAsync(selected);
    });

    private async void OnImport(object sender, RoutedEventArgs e) => await shell.RunPageActionAsync(async () =>
    {
        var selected = ViewModel.SelectedImportCandidates;
        if (!Workspace.CanEdit || !ViewModel.CanImportSelection || selected.IsEmpty) return;
        var dialog = this.Confirmation(UiText.Format($"将 {selected.Length} 个游戏加入书架？"),
            UiText.Get("加入后会自动查找封面和简介；需要你确认的结果会出现在“待核对”中。游戏文件留在原位置，重复导入会自动跳过。"), UiText.Get("加入书架"),
            UiText.Get("继续选择"), ContentDialogButton.Primary);
        if (await dialog.ShowInShellAsync() == ContentDialogResult.Primary)
            await ViewModel.ImportAsync(selected);
    });
}
