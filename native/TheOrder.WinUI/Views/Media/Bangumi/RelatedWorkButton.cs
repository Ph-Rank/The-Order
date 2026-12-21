using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

// A page can realize dozens of these at once. Construct the small tree directly
// to avoid loading a separate XAML resource and name scope for each card.
internal sealed class RelatedWorkButton : Button
{
    internal RelatedWorkCard Item { get; }
    internal CoverPresenter Picture { get; }

    internal RelatedWorkButton(RelatedWorkCard item, string kind, IImagePipeline images, string revision)
    {
        Item = item;
        Picture = new CoverPresenter
        {
            FallbackGlyph = item.Kind switch
            {
                BangumiRelationKind.Music => "\uE8D6",
                BangumiRelationKind.Anime => "\uE8B2",
                BangumiRelationKind.Book => "\uE8F1",
                _ => "\uE7FC"
            },
            Pipeline = images,
            SourceKey = ImageAddress.Remote(item.CoverUrl, revision),
            PreserveEntireImage = true,
            ImageCornerRadius = 6
        };
        var cover = new Border
        {
            Width = 62,
            Height = 86,
            CornerRadius = new(6),
            Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            Child = Picture,
            VerticalAlignment = VerticalAlignment.Center
        };
        var text = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = item.Title,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        text.Children.Add(new TextBlock
        {
            Text = item.Label.Replace(" · 查看来源", "", StringComparison.Ordinal),
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MetadataTextStyle"]
        });

        Grid.SetColumn(text, 1);
        var grid = new Grid { MinHeight = 88, ColumnSpacing = 14, Children = { cover, text } };
        grid.DefineColumns(new(62), ResponsiveGrid.Star);
        Content = grid;
        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["RelatedCardStyle"];
        AutomationProperties.SetAutomationId(this, item.Bangumi is { } bgm
            ? "BangumiRelatedSubject" + bgm.Id
            : "NextMoeRelatedWork" + item.Id);
        AutomationProperties.SetName(this, $"{item.Title}，{kind}，{item.Label}，查看详情");
        ToolTipService.SetToolTip(this, item.Title + "\n" + item.Label + " · " + item.Provider);
    }
}
