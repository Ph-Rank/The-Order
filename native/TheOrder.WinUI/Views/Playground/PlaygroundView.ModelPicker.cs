using Microsoft.UI.Xaml.Automation;
using TheOrder.Application.Playground;

namespace TheOrder.WinUI.Views;

public sealed partial class PlaygroundView
{
    // Hide starts an animation. Keep the dialog slot until ShowInShellAsync
    // returns, but only use a preview owned by the current conversation.
    private ModelPicker? modelPicker;
    private ModelPicker? CurrentPicker => modelPicker is { IsCurrent: true } ? modelPicker : null;
    private object? lastModelPickerEvidence;

    private async Task ShowModelPickerAsync()
    {
        if (modelPicker is not null) return;
        var owner = CaptureOptionsOwner();
        var picker = new ModelPicker(this, owner);
        if (picker.Preview.ModelSource != ModelBinding) modelRead.Cancel();
        modelPicker = picker;
        try
        {
            _ = RefreshCredentialAsync();
            await picker.Dialog.ShowInShellAsync();
        }
        finally
        {
            lastModelPickerEvidence = picker.Evidence;
            // Navigating away may have already started a different draft's read.
            if (picker.IsCurrent) modelRead.Cancel();
            modelPicker = null;
            var save = picker.Choice is { } chosen
                ? SaveOptionsAsync(owner.Draft.Id, chosen)
                : Task.CompletedTask;
            if (IsCurrentOptionsOwner(owner))
            {
                SyncOptions();
                await RefreshCredentialAsync();
            }
            await save;
        }
    }

    // The picker borrows the catalogue, never the conversation's credential.
    // Until Choose runs, tabs, account status and row caches belong to this dialog.
    private sealed class ModelPicker
    {
        private readonly PlaygroundView view;
        private readonly OptionsOwner owner;
        private readonly SelectorBar tabs = new();
        private readonly RadioButtons openAiMethod;
        private readonly Grid body;
        private readonly ScrollViewer listScroll;
        private readonly List<object> frameSizes = [];
        private readonly TextBox filter = new() { PlaceholderText = "搜索模型", MaxLength = 160 };
        private readonly StackPanel rows = new() { Spacing = 6 };
        private readonly Dictionary<(PlaygroundModelSource, string Id, string Name, string Pricing,
            bool Selected), Button> rowCache = [];
        private int refreshes;
        private PlaygroundModelSource? loadingRowsFor;
        private readonly TextBlock status = Label("", 13);
        private readonly Button refresh = new()
        {
            Content = PlaygroundAppearance.IconLabel("\uE72C", "刷新模型", 12),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        private readonly TextBox manual = new() { Header = "模型 ID", MaxLength = 160, Visibility = Visibility.Collapsed };
        private readonly Button manualApply = new() { Content = "使用此型号", Visibility = Visibility.Collapsed };
        private readonly Button manualToggle = new()
        {
            Content = PlaygroundAppearance.IconLabel("\uE70F", "手动填写模型 ID", 14),
            HorizontalAlignment = HorizontalAlignment.Left
        };

        public ContentDialog Dialog { get; }
        public PlaygroundConversationOptions Preview { get; private set; }
        public PlaygroundConversationOptions? Choice { get; private set; }
        public bool? Credential { get; set; }

        public bool IsCurrent => view.modelPicker == this && view.IsCurrentOptionsOwner(owner);

        public ModelPicker(PlaygroundView view, OptionsOwner owner)
        {
            this.view = view;
            this.owner = owner;
            var original = owner.Draft.Options;
            var preferred = OpenAiMethodFor(original, view.service.Snapshot.Settings);
            openAiMethod = OpenAiMethodPicker(preferred, "PlaygroundModelOpenAiMethod");
            Preview = PlaygroundEndpointPolicy.Group(original.Provider) == PlaygroundProviderKind.OpenAI
                ? OptionsForProvider(preferred)
                : original;

            AutomationProperties.SetName(filter, "搜索可用模型");
            status.Style = PlaygroundAppearance.Style("PGMetadataTextStyle");
            status.MinHeight = 20;
            var providers = new StackPanel { Spacing = 6, Children = { tabs, openAiMethod } };
            var searchRow = ResponsiveGrid.CommandRow(filter, refresh);
            var entryRow = ResponsiveGrid.CommandRow(manual, manualApply);
            // Keep the modal frame and its surrounding scrim stable across cold,
            // cached and empty catalogues. Only the results viewport scrolls.
            body = new Grid
            {
                RowSpacing = 12,
                Width = Math.Clamp((view.XamlRoot?.Size.Width ?? 760) - 120, 280, 600),
                Height = Math.Clamp((view.XamlRoot?.Size.Height ?? 760) - 256, 210, 496)
            };
            body.DefineRows(GridLength.Auto, GridLength.Auto, ResponsiveGrid.Star, GridLength.Auto, GridLength.Auto);
            var results = new Grid { RowSpacing = 4 };
            results.DefineRows(GridLength.Auto, ResponsiveGrid.Star);
            results.Children.Add(status);
            listScroll = new ScrollViewer
            {
                Content = rows,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            Grid.SetRow(listScroll, 1);
            results.Children.Add(listScroll);
            var sections = new FrameworkElement[] { providers, searchRow, results, manualToggle, entryRow };
            for (int i = 0; i < sections.Length; i++)
            {
                Grid.SetRow(sections[i], i);
                body.Children.Add(sections[i]);
            }
            body.SizeChanged += (_, e) =>
            {
                if (frameSizes.Count < 32 && e.NewSize.Width > 0 && e.NewSize.Height > 0)
                    frameSizes.Add(new { width = e.NewSize.Width, height = e.NewSize.Height });
            };
            Dialog = new ContentDialog
            {
                XamlRoot = view.XamlRoot,
                Title = "选择模型",
                RequestedTheme = view.PaletteTheme,
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.None,
                Content = body
            };
            Dialog.Opened += (_, _) => filter.Focus(FocusState.Programmatic);
            PlaygroundAppearance.Scope(Dialog);
            Dialog.Style = PlaygroundAppearance.Style("PGDialog");
            Dialog.CloseButtonStyle = PlaygroundAppearance.Style("PGDialogAction");
            Dialog.Resources["ContentDialogMaxWidth"] = 700d;
            ConnectControls();
            StyleContent(body);
        }

        private void ConnectControls()
        {
            AutomationProperties.SetName(tabs, UiText.Get("模型服务商"));
            var group = PlaygroundEndpointPolicy.Group(Preview.Provider);
            foreach (var kind in ProviderGroups)
            {
                var tab = new SelectorBarItem { Text = ProviderName(kind), Tag = kind };
                AutomationProperties.SetAutomationId(tab, "PlaygroundModelsProvider" + kind);
                tabs.Items.Add(tab);
                if (kind == group) tabs.SelectedItem = tab;
            }
            tabs.SelectionChanged += async (_, _) =>
            {
                if (tabs.SelectedItem?.Tag is PlaygroundProviderKind kind)
                    await PreviewProviderAsync(kind == PlaygroundProviderKind.OpenAI
                        ? SelectedOpenAiMethod(openAiMethod)
                        : kind);
            };
            openAiMethod.SelectionChanged += async (_, _) =>
            {
                if (openAiMethod.SelectedIndex >= 0 && openAiMethod.Visibility == Visibility.Visible)
                    await PreviewProviderAsync(SelectedOpenAiMethod(openAiMethod));
            };
            filter.TextChanged += (_, _) => Populate();
            refresh.Click += async (_, _) => await view.LoadModelsAsync();
            manualToggle.Click += (_, _) =>
            {
                if (!IsCurrent) return;
                manual.Text = Preview.Model;
                manual.Visibility = manualApply.Visibility = manual.Visibility == Visibility.Collapsed
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            };
            manualApply.Click += (_, _) => Choose(manual.Text);
        }

        private PlaygroundConversationOptions OptionsForProvider(PlaygroundProviderKind kind)
        {
            var saved = owner.Draft.Options;
            if (saved.Provider == kind) return saved;
            return saved.WithConnection(view.service.Snapshot.Settings.ConnectionFor(kind));
        }

        private async Task PreviewProviderAsync(PlaygroundProviderKind kind)
        {
            if (!IsCurrent || kind == Preview.Provider) return;
            view.modelRead.Cancel();
            Preview = OptionsForProvider(kind);
            manual.Text = Preview.Model;
            await view.RefreshCredentialAsync();
        }

        private void Choose(string id)
        {
            id = id.Trim();
            if (id.Length == 0 || !IsCurrent) return;
            try
            {
                var caps = view.service.Capabilities(Preview.Provider, Preview.Endpoint, id);
                Choice = Preview with
                {
                    Model = id,
                    ReasoningEffort = caps.PreferredEffort(Preview.ReasoningEffort)
                };
                owner.Draft.Options = Choice;
                Dialog.Hide();
            }
            catch (PlaygroundProviderException error)
            {
                status.Text = error.Failure.Message;
                status.Opacity = 1;
            }
            catch
            {
                status.Text = "模型 ID 无效，请检查后重试。";
                status.Opacity = 1;
            }
        }

        public void Populate()
        {
            if (!IsCurrent) return;
            var group = PlaygroundEndpointPolicy.Group(Preview.Provider);
            openAiMethod.Visibility = group == PlaygroundProviderKind.OpenAI
                ? Visibility.Visible
                : Visibility.Collapsed;
            refreshes++;
            string term = filter.Text.Trim();
            var wantedRows = new List<Button>();
            foreach (var item in view.CurrentModels)
            {
                if (term.Length == 0 || item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || item.Id.Contains(term, StringComparison.OrdinalIgnoreCase))
                    wantedRows.Add(RowFor(item));
            }

            bool newCatalogue = !view.ModelsLoading && loadingRowsFor == Preview.ModelSource
                && !rows.Children.SequenceEqual(wantedRows);
            loadingRowsFor = view.ModelsLoading ? Preview.ModelSource : null;
            for (int i = 0; i < wantedRows.Count; i++)
            {
                var button = wantedRows[i];
                if (i < rows.Children.Count && ReferenceEquals(rows.Children[i], button)) continue;
                if (rows.Children.Contains(button)) rows.Children.Remove(button);
                rows.Children.Insert(i, button);
            }
            while (rows.Children.Count > wantedRows.Count)
                rows.Children.RemoveAt(rows.Children.Count - 1);
            if (newCatalogue && wantedRows.Count > 0) InteractionMotion.RevealContent(rows, .66f);
            status.Text = view.ModelCatalogueStatus;
            if (status.Text.Length == 0 && rows.Children.Count == 0) status.Text = "没有匹配的型号。";
            status.Opacity = status.Text.Length == 0 ? 0 : 1;
            refresh.IsEnabled = view.CanLoadModels && !view.ModelsLoading;
        }

        private Button RowFor(PlaygroundModel item)
        {
            var source = Preview.ModelSource;
            string displayName = ModelDisplayName(item.Id, item.Name);
            var quotedAt = DateTimeOffset.UtcNow;
            string pricing = PlaygroundPricing.Describe(source.Provider, item.Id, quotedAt);
            bool selected = item.Id == Preview.Model;
            var key = (source, item.Id, displayName, pricing, selected);
            if (rowCache.TryGetValue(key, out var cached)) return cached;

            var quote = PlaygroundPricing.Quote(source.Provider, item.Id, quotedAt);
            var name = Label(displayName, 15);
            name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var price = Label(pricing, 12);
            price.Style = PlaygroundAppearance.Style("PGMetadataTextStyle");
            var text = new StackPanel { Spacing = 4, Children = { name, price } };
            var row = new Grid { ColumnSpacing = 12 };
            row.DefineColumns(ResponsiveGrid.Star, GridLength.Auto);
            row.Children.Add(text);
            if (selected)
            {
                var check = PlaygroundAppearance.Icon("\uE73E", 14);
                check.Foreground = PlaygroundAppearance.Brush(view, "PGPrimaryBrush");
                check.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(check, 1);
                row.Children.Add(check);
            }
            var button = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(14, 12, 14, 12)
            };
            PlaygroundAppearance.Apply(button, "PGButton");
            if (selected && !PlaygroundAppearance.HighContrast) button.Background = PlaygroundAppearance.Brush(view, "PGSelectionBrush");
            AutomationProperties.SetName(button, "使用 " + displayName + "，" + pricing);
            string details = "模型 ID：" + item.Id + (quote is null ? "" : "\n" + quote.Notice
                + "\n核验日期：" + quote.VerifiedAt.ToString("yyyy-MM-dd") + "\n" + quote.SourceUrl);
            AutomationProperties.SetHelpText(button, details);
            ToolTipService.SetToolTip(button, new TextBlock
            {
                Text = details,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 440
            });
            button.Click += (_, _) =>
            {
                if (source == Preview.ModelSource) Choose(item.Id);
            };
            rowCache.Add(key, button);
            return button;
        }

        public object Evidence => new
        {
            provider = IsCurrent ? Preview.Provider.ToString() : null,
            width = body.ActualWidth,
            height = body.ActualHeight,
            providerLabels = tabs.Items.Select(tab => tab.Text).ToArray(),
            viewportWidth = listScroll.ActualWidth,
            viewportHeight = listScroll.ActualHeight,
            visibleRows = rows.Children.Count,
            createdRows = rowCache.Count,
            refreshes,
            frameSizes = frameSizes.ToArray(),
            status = status.Text
        };
    }
}
