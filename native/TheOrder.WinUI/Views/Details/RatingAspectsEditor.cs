using System.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

internal sealed class RatingAspectsEditor : UserControl
{
    private static readonly (string Id, string Label)[] Aspects =
    [
        ("Art", "画面"), ("Story", "剧情"), ("Music", "音乐"), ("Character", "角色"),
        ("Route", "路线设计"), ("System", "系统交互"), ("Voice", "配音"), ("ReplayValue", "重玩价值")
    ];

    private readonly Grid fields = new() { ColumnSpacing = 10, RowSpacing = 10 };
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly Button clear = new() { Content = UiText.Get("清除评分") };
    private readonly TextBox[] inputs = new TextBox[Aspects.Length];
    private AspectRatingDraft? draft;
    private AspectRatingDraft? observed;
    private bool refreshing;
    private int columns;

    internal AspectRatingDraft? Draft
    {
        get => draft;
        set
        {
            if (draft == value) return;
            draft = value;
            ObserveDraft();
        }
    }

    internal bool IsBatch { get; init; }

    internal RatingAspectsEditor()
    {
        var heading = new Grid { ColumnSpacing = 8 };
        heading.DefineColumns(ResponsiveGrid.Star, GridLength.Auto);
        heading.Children.Add(new TextBlock
        {
            Text = UiText.Get("八维评分"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center
        });
        clear.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CommandButtonStyle"];
        summary.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SecondaryTextStyle"];
        Grid.SetColumn(clear, 1);
        heading.Children.Add(clear);
        clear.Click += (_, _) => Draft?.Clear();
        AutomationProperties.SetAutomationId(clear, "ClearAspectRating");
        AutomationProperties.SetAutomationId(summary, "AspectRatingSummary");
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        for (int i = 0; i < inputs.Length; i++)
        {
            var (id, label) = Aspects[i];
            int index = i;
            var scope = new InputScope();
            scope.Names.Add(new InputScopeName { NameValue = InputScopeNameValue.Number });
            var input = new TextBox
            {
                Header = UiText.Get(label),
                PlaceholderText = "1–10",
                InputScope = scope,
                MaxLength = 3,
                MinWidth = 0
            };
            AutomationProperties.SetAutomationId(input, "Rating" + id);
            AutomationProperties.SetName(input, UiText.Get(label));
            input.TextChanged += (_, _) =>
            {
                if (!refreshing) Draft?.SetScore(index, input.Text);
            };
            inputs[i] = input;
            fields.Children.Add(input);
        }
        Content = new StackPanel { Spacing = 8, Children = { heading, fields, summary } };
        ArrangeFields(2);
        SizeChanged += (_, args) => ArrangeFields(args.NewSize.Width switch { >= 824 => 8, >= 470 => 4, _ => 2 });
        Loaded += (_, _) => ObserveDraft();
        Unloaded += (_, _) => SetObserved(null);
        Refresh();
    }

    private void ObserveDraft()
    {
        SetObserved(IsLoaded ? Draft : null);
        Refresh();
    }

    private void SetObserved(AspectRatingDraft? value)
    {
        if (observed == value) return;
        if (observed is not null) observed.PropertyChanged -= DraftChanged;
        observed = value;
        if (observed is not null) observed.PropertyChanged += DraftChanged;
    }

    private void DraftChanged(object? sender, PropertyChangedEventArgs args) => Refresh();

    private void ArrangeFields(int wanted)
    {
        if (columns == wanted) return;
        columns = wanted;
        fields.ColumnDefinitions.Clear();
        fields.RowDefinitions.Clear();
        for (int i = 0; i < columns; i++)
            fields.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < inputs.Length / columns; i++)
            fields.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (int i = 0; i < inputs.Length; i++)
        {
            Grid.SetRow(inputs[i], i / columns);
            Grid.SetColumn(inputs[i], i % columns);
        }
    }

    private void Refresh()
    {
        var draft = Draft;
        refreshing = true;
        try
        {
            for (int i = 0; i < inputs.Length; i++)
            {
                var text = draft?.GetScore(i) ?? "";
                if (inputs[i].Text != text) inputs[i].Text = text;
            }
        }
        finally
        {
            refreshing = false;
        }

        clear.Visibility = !IsBatch && draft is { IsCleared: false }
            && (draft.PreviousOverall.HasValue || draft.HasInput)
            ? Visibility.Visible : Visibility.Collapsed;
        summary.Text = draft switch
        {
            { Preview: { } rating } => UiText.Format($"八项均分 {rating.Average:0.###} / 10 · 单分平台 {rating.Rounded} / 10"),
            { IsCleared: true } => UiText.Get("保存后清除本机评分。"),
            { HasInput: true } => UiText.Get("请为八个维度分别填写 1 至 10 的整数。"),
            { IsDirty: true } => UiText.Get("请补全八项，或点击“清除评分”。"),
            { PreviousOverall: { } overall } => UiText.Format($"原总分 {overall:0.###} / 10 · 填写八项后更新"),
            _ => IsBatch ? UiText.Get("八项留空时保留原评分。") : UiText.Get("每项 1 至 10 分。")
        };
    }
}
