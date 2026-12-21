using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using TheOrder.Domain;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

internal sealed class PersonalEditDialog : ContentDialog
{
    internal PersonalEditDialog(PersonalDraft draft, Func<PersonalDraft, Task<ClientResult>> save)
    {
        Title = UiText.Get("编辑作品");
        var name = Field("个人名称", "SingleEditName", draft.Name, 2000);
        var status = new SelectedFirstComboBox
        {
            Header = UiText.Get("游玩状态"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            OptionsSource = StatusNames.EditOptions(),
            OptionIndex = GameProgress.Ordered.IndexOf(draft.Status)
        };
        AutomationProperties.SetAutomationId(status, "SingleEditStatus");
        var favorite = new SelectedFirstComboBox
        {
            Header = UiText.Get("收藏"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            OptionsSource = new[] { UiText.Get("未收藏"), UiText.Get("已收藏") },
            OptionIndex = draft.Favorite ? 1 : 0
        };
        AutomationProperties.SetAutomationId(favorite, "SingleEditFavorite");
        var rating = new RatingAspectsEditor { Draft = draft.AspectScores };
        AutomationProperties.SetAutomationId(rating, "SingleEditRating");
        var categories = Field("分类（逗号或换行分隔）", "SingleEditCategories", draft.Categories);
        var tags = Field("个人标签（逗号或换行分隔）", "SingleEditTags", draft.Tags);
        var notes = Field("我的笔记", "SingleEditNotes", draft.Notes);
        notes.AcceptsReturn = true;
        notes.TextWrapping = TextWrapping.Wrap;
        notes.MinHeight = 80;
        Configure("保存", () =>
        {
            draft.Name = name.Text;
            draft.Favorite = favorite.OptionIndex == 1;
            if (status.OptionIndex >= 0) draft.Status = GameProgress.Ordered[status.OptionIndex];
            draft.Categories = categories.Text;
            draft.Tags = tags.Text;
            draft.Notes = notes.Text;
            return draft.IsDirty ? save(draft) : null;
        }, name, ResponsiveGrid.FieldRow(status, favorite), rating, ResponsiveGrid.FieldRow(categories, tags), notes);
    }

    internal PersonalEditDialog(ImmutableArray<string> ids, WorkspaceViewModel workspace)
    {
        Title = UiText.Format($"批量修改 {ids.Length} 部作品");
        var keep = UiText.Get("保持不变");
        var status = new SelectedFirstComboBox
        {
            Header = UiText.Get("游玩状态"),
            OptionsSource = new[] { keep }.Concat(StatusNames.EditOptions()).ToArray(),
            OptionIndex = 0
        };
        var favorite = new SelectedFirstComboBox
        {
            Header = UiText.Get("收藏"),
            OptionsSource = new[] { keep, UiText.Get("收藏"), UiText.Get("取消收藏") },
            OptionIndex = 0
        };
        var scores = new AspectRatingDraft();
        var rating = new RatingAspectsEditor { IsBatch = true, Draft = scores };
        AutomationProperties.SetAutomationId(rating, "BatchPersonalRating");
        var categories = new TextBox { Header = UiText.Get("分类（逗号或换行分隔）") };
        var tags = new TextBox { Header = UiText.Get("个人标签（逗号或换行分隔）") };
        var remove = new CheckBox { Content = UiText.Get("移除这些分类和标签（默认追加）") };
        Configure("保存一次修改", () => workspace.ApplyBatchAsync(ids,
            status.OptionIndex > 0 ? new Change<string>(true, GameProgress.Ordered[status.OptionIndex - 1]) : default,
            new Change<bool>(favorite.OptionIndex > 0, favorite.OptionIndex == 1),
            categories.Text, tags.Text, remove.IsChecked == true, aspectScores: scores.Change),
            ResponsiveGrid.FieldRow(status, favorite), rating, ResponsiveGrid.FieldRow(categories, tags), remove);
    }

    private void Configure(string primary, Func<Task<ClientResult>?> saveIfChanged, params UIElement[] fields)
    {
        PrimaryButtonText = UiText.Get(primary);
        CloseButtonText = UiText.Get("取消");
        DefaultButton = ContentDialogButton.Primary;
        var failure = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        Resources["ContentDialogMaxWidth"] = 760d;
        var panel = new StackPanel { Spacing = 16, Padding = new Thickness(0, 0, 12, 4) };
        foreach (var field in fields) panel.Children.Add(field);
        panel.Children.Add(failure);
        var scroll = new ScrollViewer
        {
            Content = panel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        Content = scroll;
        Opened += (_, _) =>
        {
            scroll.Width = Math.Clamp(XamlRoot.Size.Width - 96, 240, 708);
            scroll.MaxHeight = Math.Clamp(XamlRoot.Size.Height - 230, 160, 590);
        };
        var saving = false;
        Closing += (_, args) =>
        {
            if (saving) args.Cancel = true;
        };
        PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            var deferral = args.GetDeferral();
            saving = true;
            IsPrimaryButtonEnabled = false;
            scroll.IsEnabled = false;
            failure.IsOpen = false;
            try
            {
                if (saveIfChanged() is not { } pending)
                {
                    args.Cancel = false;
                    return;
                }
                var result = await pending;
                args.Cancel = !result.IsCommitted;
                if (args.Cancel)
                {
                    failure.Message = result.Message;
                    failure.IsOpen = true;
                    failure.StartBringIntoView();
                }
            }
            catch (Exception)
            {
                failure.Message = UiText.Get("保存未能完成，请重试。修改仍保留在窗口中。");
                failure.IsOpen = true;
            }
            finally
            {
                saving = false;
                scroll.IsEnabled = true;
                IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };
    }

    private static TextBox Field(string header, string id, string value, int maxLength = 0)
    {
        var field = new TextBox { Header = UiText.Get(header), Text = value, MaxLength = maxLength };
        AutomationProperties.SetAutomationId(field, id);
        AutomationProperties.SetName(field, UiText.Get(header));
        return field;
    }
}
