using Microsoft.UI.Xaml.Automation;

namespace TheOrder.WinUI.Views;

[Microsoft.UI.Xaml.Markup.ContentProperty(Name = nameof(Icon))]
public sealed class SettingsTile
{
    public UIElement Icon { get; set; } = null!;
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public bool HasSubtitle => Subtitle.Length > 0;
}

public sealed partial class SettingsPage
{
    private sealed record SettingsCategory(Button Entry, FrameworkElement Panel);

    private readonly SettingsCategory[] categories;
    private SettingsCategory? currentCategory;

    private void OnCategoryClick(object sender, RoutedEventArgs e) => OpenCategory((Button)sender);

    private void OnSettingsBack(object sender, RoutedEventArgs e) => TryGoBack();

    internal bool TryGoBack()
    {
        if (currentCategory is not { } previous) return false;
        currentCategory = null;
        if (previous.Entry == SourcesCategory) CloseTokenEditor(VndbEditor, VndbToken);
        SettingsScroll.ChangeView(null, 0, null, true);
        previous.Panel.Visibility = Visibility.Collapsed;
        SettingsDetail.Visibility = Visibility.Collapsed;
        InteractionMotion.StopPage(SettingsDetail);
        InteractionMotion.EnterPage(SettingsOverviewScroll, PageMotion.Back);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded && currentCategory is null) previous.Entry.Focus(FocusState.Programmatic);
        });
        return true;
    }

    internal void RevealSources() => OpenCategory(SourcesCategory, NextMoeSection);
    internal void RevealVndb() => OpenCategory(SourcesCategory, VndbSection);
    internal void RevealBangumi() => OpenCategory(SourcesCategory, BangumiSection);
    internal void RevealUpdates() => OpenCategory(UpdatesCategory);
    internal void RevealGameAssistant() => OpenCategory(LaunchCategory, GameAssistantSection);

    private void ResizeDetailHeading()
    {
        bool showHelp = currentCategory?.Entry == HelpCategory;
        SettingsDetailHeading.Width = showHelp ? HelpPanel.Width : SettingsColumn.Width;
        var side = (showHelp ? HelpPanel.Width < UserGuideView.CompactWidth : SettingsRoot.ActualWidth < 520) ? 16 : showHelp ? 24 : 32;
        SettingsDetailHeading.Padding = new Thickness(side, 0, side, 16);
    }

    private void OpenCategory(Button entry, FrameworkElement? anchor = null)
    {
        var category = categories.First(item => item.Entry == entry);
        if (currentCategory != category)
        {
            if (currentCategory is { } previous) previous.Panel.Visibility = Visibility.Collapsed;
            bool showHelp = entry == HelpCategory;
            if (showHelp) HelpPanel.EnsureContent();
            currentCategory = category;
            SettingsScroll.Visibility = showHelp ? Visibility.Collapsed : Visibility.Visible;
            ResizeDetailHeading();
            category.Panel.Visibility = Visibility.Visible;
            SettingsCategoryTitle.Text = AutomationProperties.GetName(entry);
            SettingsOverviewScroll.Visibility = Visibility.Collapsed;
            InteractionMotion.StopPage(SettingsOverviewScroll);
            InteractionMotion.EnterPage(SettingsDetail, PageMotion.Forward);
            SettingsScroll.ChangeView(null, 0, null, true);
            if (entry == LaunchCategory) RefreshGuideSettings();
            if (entry == BackupCategory) _ = RefreshImageCacheAsync();
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded || currentCategory != category) return;
            if (anchor is null)
                SettingsBack.Focus(FocusState.Programmatic);
            else
                anchor.StartBringIntoView(new BringIntoViewOptions
                {
                    VerticalAlignmentRatio = 0,
                    AnimationDesired = false
                });
        });
    }
}
