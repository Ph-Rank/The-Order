using static TheOrder.WinUI.FixtureControls;

namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage
{
    internal void ChooseUpdateChannelTest(int index) => UpdateChannelChoice.OptionIndex = index;

    private static bool IsVisible(DependencyObject control)
    {
        if (control is FrameworkElement { IsLoaded: false }) return false;
        for (var current = control; current is not null; current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
            if (current is FrameworkElement { Visibility: Visibility.Collapsed })
                return false;
        return true;
    }

    internal object LayoutEvidence()
    {
        FrameworkElement column = currentCategory is null ? SettingsOverviewColumn : SettingsColumn;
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
                return new
                {
                    entry.Name,
                    visible = IsVisible(entry),
                    x = origin.X,
                    y = origin.Y,
                    width = entry.ActualWidth,
                    height = entry.ActualHeight
                };
            }).ToArray(),
            actionCaptions = VisualTree.Descendants(column).OfType<Button>().Where(IsVisible)
                .Select(button => button.Content as string).Where(caption => caption is not null).ToArray(),
            controls = VisualTree.Descendants(SettingsColumn)
                .Where(element => element is SelectedFirstComboBox or PasswordBox).Select(control =>
                {
                    var point = control.TransformToVisual(SettingsColumn).TransformPoint(new Windows.Foundation.Point());
                    return new
                    {
                        control.Name,
                        visible = IsLoaded && IsVisible(control),
                        alignment = control.HorizontalAlignment.ToString(),
                        x = point.X,
                        width = control.ActualWidth,
                        fits = point.X + control.ActualWidth <= SettingsColumn.ActualWidth + .5
                    };
                }).ToArray(),
            headings = VisualTree.Descendants(column).OfType<TextBlock>()
                .Where(text => text.Text.Length > 0 && IsVisible(text))
                .Select(text => text.Text).ToArray()
        };
    }

    private IEnumerable<Expander> SettingsExpanders =>
        [ApiKeyPanel, GlobalLocaleToolSection, GlobalMagpieToolSection, UpdateNotes];

    // These isolated Test entry points use the same category navigation as the settings buttons.
    internal void RevealSettingsTest(string value)
    {
        switch (value)
        {
            case "settings-collapse-all":
                foreach (var group in SettingsExpanders) group.IsExpanded = false;
                goto case "settings-top";
            case "settings-top":
                TryGoBack();
                SettingsOverviewScroll.ChangeView(null, 0, null, true);
                break;
            case "settings-appearance":
                OpenCategory(AppearanceCategory);
                break;
            case "settings-application":
                OpenCategory(AppearanceCategory, WindowAndTraySection);
                break;
            case "settings-guide":
                RevealGameAssistant();
                break;
            case "settings-launch":
                OpenCategory(LaunchCategory);
                break;
            case "settings-library":
                OpenCategory(LibraryCategory);
                break;
            case "settings-backups":
                OpenCategory(BackupCategory);
                break;
            case "settings-update":
                RevealUpdates();
                break;
            case "settings-bangumi":
                RevealBangumi();
                break;
            case "settings-sync":
            case "settings-online":
                RevealSources();
                break;
            case "settings-api" or "settings-api-edit" or "settings-api-close":
                RevealSources();
                UpdateLayout();
                FixtureElements<Expander>(this).Single(e => e.Name == nameof(ApiKeyPanel)).IsExpanded =
                    value != "settings-api-close";
                UpdateLayout();
                if (value == "settings-api-edit" && FixtureElements<StackPanel>(this)
                    .Single(p => p.Name == nameof(CredentialEditor)).Visibility != Visibility.Visible)
                    VisualTree.Invoke(FixtureElements<Button>(this).Single(b => b.Name == nameof(ChangeCredentialButton)));
                break;
            case "settings-token" or "settings-token-close":
                // Drive the existing editor controls only. No credentials are submitted.
                RevealSources();
                UpdateLayout();
                VisualTree.Invoke(FixtureControl<Button>(this,
                    value == "settings-token-close" ? "BangumiCloseEditor" : "BangumiAuthorize"));
                break;
            default: throw new InvalidDataException("Unknown bounded settings section.");
        }
        UpdateLayout();
    }
}
