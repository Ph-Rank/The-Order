using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Windows.System;

namespace TheOrder.WinUI.Views;

public sealed partial class DetailsPage
{
    private async void OnFindTitle(object sender, RoutedEventArgs e) => await shell.RunPageActionAsync(async () =>
    {
        if (ViewModel.SelectedId is not { } game || !await shell.ResolveUnsavedAsync()
            || ViewModel.SelectedId != game || !ViewModel.CanEdit || !IsLoaded)
            return;
        await FindTitleAsync(game);
    });

    private async Task FindTitleAsync(string game)
    {
        using var dismissed = new CancellationTokenSource();
        CancellationTokenSource? searching = null;
        RecognitionTitleMatches? matches = null;
        var query = new TextBox
        {
            Header = UiText.Get("作品名称"),
            PlaceholderText = UiText.Get("输入中文译名、原名或别名"),
            Text = ViewModel.Draft?.Source.Entry.Name ?? "",
            MaxLength = 512
        };
        var search = new Button { Content = ShellDialog.SymbolLabel("\uE721", UiText.Get("查找")) };
        AutomationProperties.SetName(search, UiText.Get("查找"));
        var status = new TextBlock
        {
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SecondaryTextStyle"],
            TextWrapping = TextWrapping.Wrap
        };
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 300,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(query, "RecognitionTitleQuery");
        AutomationProperties.SetAutomationId(search, "RecognitionTitleSearch");
        AutomationProperties.SetAutomationId(list, "RecognitionTitleMatches");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = UiText.Get("按名称查找并关联"),
            PrimaryButtonText = UiText.Get("关联所选作品"),
            IsPrimaryButtonEnabled = false,
            CloseButtonText = UiText.Get("取消")
        };
        dialog.Resources["ContentDialogMaxWidth"] = 680d;
        var body = ShellDialog.Panel(ResponsiveGrid.CommandRow(query, search), status, list);
        body.Width = Math.Clamp(XamlRoot.Size.Width - 128, 260, 568);
        dialog.Content = body;
        dialog.Opened += (_, _) =>
        {
            query.Focus(FocusState.Programmatic);
            query.SelectAll();
        };
        query.TextChanged += (_, _) => Clear();
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = matches is not null &&
            list.SelectedItem is ListViewItem;
        search.Click += async (_, _) => await SearchAsync();
        query.KeyDown += async (_, args) =>
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                await SearchAsync();
            }
        };
        Clear();

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowInShellAsync();
        }
        finally
        {
            dismissed.Cancel();
        }
        if (result == ContentDialogResult.Primary && ViewModel.SelectedId == game && matches is not null
            && list.SelectedItem is ListViewItem { Tag: string workId })
            await Recognition.LinkTitleMatchAsync(matches, workId);

        void Clear()
        {
            searching?.Cancel();
            matches = null;
            list.Items.Clear();
            list.Visibility = Visibility.Collapsed;
            status.Text = "";
            status.Visibility = Visibility.Collapsed;
            search.IsEnabled = !string.IsNullOrWhiteSpace(query.Text);
            dialog.IsPrimaryButtonEnabled = false;
        }

        async Task SearchAsync()
        {
            if (string.IsNullOrWhiteSpace(query.Text) || dismissed.IsCancellationRequested) return;
            Clear();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(dismissed.Token);
            searching = stop;
            search.IsEnabled = false;
            status.Visibility = Visibility.Visible;
            status.Text = UiText.Get("正在搜索在线目录…");
            try
            {
                var found = await Recognition.FindByTitleAsync(game, query.Text, stop.Token);
                if (stop.IsCancellationRequested || ViewModel.SelectedId != game) return;
                matches = found;
                foreach (var work in found.Results)
                {
                    var facts = string.Join(" · ", new[] { work.OriginalTitle != work.Title ? work.OriginalTitle : null,
                        work.ReleaseDate, string.Join(" / ", work.Developers), $"#{work.Id}" }
                            .Where(s => !string.IsNullOrWhiteSpace(s)));
                    list.Items.Add(new ListViewItem
                    {
                        Tag = work.Id,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = new StackPanel
                        {
                            Spacing = 4,
                            Margin = new Thickness(0, 9, 0, 9),
                            Children =
                            {
                                new TextBlock
                                {
                                    Text = work.Title, TextWrapping = TextWrapping.Wrap,
                                    FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                                },
                                new TextBlock
                                {
                                    Text = facts, TextWrapping = TextWrapping.Wrap,
                                    Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MetadataTextStyle"]
                                }
                            }
                        }
                    });
                }
                list.Visibility = list.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                status.Text = UiText.Get(found.HasMore ? "还有更多候选，可以用更完整的名称缩小范围。"
                    : list.Items.Count == 0 ? "本次搜索没有结果。" : "请核对原名、版本与开发商，再选择关联。");
            }
            catch (OperationCanceledException)
            {
                if (!stop.IsCancellationRequested) status.Text = UiText.Get("资料访问方式已变化，请重新查找。");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!stop.IsCancellationRequested)
                    status.Text = ex is OnlineException ? ex.Message : UiText.Get("在线搜索未完成，请重试。");
            }
            finally
            {
                if (ReferenceEquals(searching, stop))
                {
                    searching = null;
                    search.IsEnabled = !string.IsNullOrWhiteSpace(query.Text);
                }
            }
        }
    }
}
