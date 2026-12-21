using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;
using Windows.UI.Text;

namespace TheOrder.WinUI.Views;

// One bounded WinUI tree per render. Only an article can supply figures and
// remote images. A message owns its own link authority and citation numbers.
internal sealed class MarkdownLayout
{
    private const int NodeLimit = 4096;
    private readonly MarkdownView? article;
    private readonly PlaygroundMarkdownView? message;
    private int nodes;

    public MarkdownLayout(MarkdownView article) => this.article = article;
    public MarkdownLayout(PlaygroundMarkdownView message) => this.message = message;

    private bool Chat => message is not null;
    private double FontSize => Chat ? 15.5 : 15;
    private FontFamily Mono => Chat ? PlaygroundMarkdownView.Monospace : MarkdownView.Monospace;

    private TextBlock Plain(string text)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = FontSize,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        if (Chat) label.LineHeight = 27;
        return label;
    }

    public void Render(string text)
    {
        StackPanel panel = (StackPanel?)article ?? message!;
        try
        {
            Blocks(MarkdownContent.Parse(text), panel, 0);
        }
        catch
        {
            panel.Children.Clear();
            message?.ClearFormatting();
            panel.Children.Add(Plain(text));
        }
        if (text.Length > MarkdownContent.MaximumCharacters)
            panel.Children.Add(Plain(Chat ? "内容超过本次显示上限，原始消息仍保留。" : UiText.Get("内容超过显示长度限制；原始文本已保留。")));
    }

    private Border Rule(Border border, string brush)
    {
        if (message is not null)
            message.StyleRule(border);
        else if (border.Height == 1)
            border.Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources[brush];
        else border.BorderBrush = (Brush)Microsoft.UI.Xaml.Application.Current.Resources[brush];
        return border;
    }

    private void Blocks(ContainerBlock source, Panel target, int depth)
    {
        if (depth > 16) return;
        foreach (var block in source)
        {
            if (++nodes > NodeLimit)
            {
                target.Children.Add(Plain(Chat ? "本条消息较长，已达到显示上限。" : UiText.Get("内容较长，已达到本页显示上限。")));
                return;
            }
            switch (block)
            {
                case CodeBlock code:
                    string text = code.Lines.ToString();
                    var body = new TextBlock
                    {
                        Text = text,
                        FontFamily = Mono,
                        FontSize = 13,
                        IsTextSelectionEnabled = true
                    };
                    var scroll = new ScrollViewer
                    {
                        Content = body,
                        HorizontalScrollMode = ScrollMode.Enabled,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
                    };
                    target.Children.Add(message is not null ? message.Code(text, scroll) : new Border
                    {
                        Child = scroll,
                        Padding = new Thickness(12),
                        CornerRadius = new CornerRadius(6),
                        Background =
                            (Brush)Microsoft.UI.Xaml.Application.Current.Resources["SubtleFillColorSecondaryBrush"]
                    });
                    break;
                case Table table:
                    target.Children.Add(TableView(table, depth));
                    break;
                case ListBlock list:
                    int number = int.TryParse(list.OrderedStart, out int start) ? start : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var row = new Grid { ColumnSpacing = 8 };
                        row.DefineColumns(GridLength.Auto, ResponsiveGrid.Star);
                        row.Children.Add(Plain(list.IsOrdered ? (number++) + "." : "•"));
                        var entry = new StackPanel { Spacing = 6 };
                        Blocks(item, entry, depth + 1);
                        Grid.SetColumn(entry, 1);
                        row.Children.Add(entry);
                        target.Children.Add(row);
                    }
                    break;
                case QuoteBlock quote:
                    var contents = new StackPanel { Spacing = 8 };
                    Blocks(quote, contents, depth + 1);
                    target.Children.Add(Rule(new Border
                    {
                        Child = contents,
                        Padding = Chat ? new(14, 3, 0, 3) : new(12, 4, 0, 4),
                        BorderThickness = new Thickness(Chat ? 2 : 3, 0, 0, 0)
                    }, "AccentBrush"));
                    break;
                case ThematicBreakBlock:
                    target.Children.Add(Rule(new Border { Height = 1 }, "DividerBrush"));
                    break;
                case ParagraphBlock
                {
                    Inline.FirstChild: LinkInline
                    {
                        IsImage: true, Url: { } url,
                        NextSibling: null
                    } image
                }
                    when article?.CreateEmbeddedFigure?.Invoke(url, Alt(image)) is { } figure:
                    target.Children.Add(figure);
                    break;
                case LeafBlock leaf:
                    var rich = new RichTextBlock
                    {
                        FontSize = FontSize,
                        LineHeight = Chat ? 27 : 26,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    };
                    if (leaf is HeadingBlock heading)
                    {
                        rich.FontSize = Math.Max(16, Chat ? 23 - heading.Level : 28 - heading.Level * 2);
                        rich.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                    }
                    var paragraph = new Paragraph();
                    if (leaf.Inline is not null)
                        Inlines(leaf.Inline, paragraph.Inlines, target, Chat ? 0 : depth + 1, false);
                    rich.Blocks.Add(paragraph);
                    target.Children.Add(rich);
                    break;
                case ContainerBlock nested:
                    Blocks(nested, target, depth + 1);
                    break;
            }
        }
    }

    private ScrollViewer TableView(Table table, int depth)
    {
        var grid = new Grid { ColumnSpacing = Chat ? 8 : 12, RowSpacing = Chat ? 6 : 8 };
        foreach (var row in table.OfType<TableRow>().Take(100))
        {
            int column = 0;
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            foreach (var cell in row.OfType<TableCell>().Take(20))
            {
                if (grid.ColumnDefinitions.Count <= column)
                    grid.ColumnDefinitions.Add(new() { Width = Chat ? GridLength.Auto : ResponsiveGrid.Star });
                var body = new StackPanel { MinWidth = 100, MaxWidth = Chat ? 340 : 380, Spacing = 6 };
                Blocks(cell, body, depth + 1);
                var line = Rule(new Border
                {
                    Child = body,
                    Padding = new Thickness(8),
                    BorderThickness = new Thickness(0, 0, 0, 1)
                }, "DividerBrush");
                Grid.SetColumn(line, column++);
                Grid.SetRow(line, grid.RowDefinitions.Count - 1);
                grid.Children.Add(line);
            }
        }
        return new ScrollViewer
        {
            Content = grid,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled
        };
    }

    private static string Alt(LinkInline link) =>
        string.Concat(link.OfType<LiteralInline>().Select(x => x.Content.ToString()));

    private Hyperlink? Link(string? url, bool automatic = false) =>
        message is not null ? message.Link(url) : article!.Link(url, automatic);

    private void Inlines(ContainerInline source, InlineCollection target, Panel images, int depth, bool inLink)
    {
        if (depth > 24) return;
        for (var item = source.FirstChild; item is not null; item = item.NextSibling)
        {
            if (++nodes > NodeLimit) return;
            switch (item)
            {
                case LiteralInline literal:
                    var text = literal.Content.ToString();
                    if (message is null)
                    {
                        target.Add(new Run { Text = text });
                        break;
                    }
                    if (item.NextSibling is LiteralInline)
                    {
                        var all = new System.Text.StringBuilder(text);
                        while (item.NextSibling is LiteralInline next && nodes < NodeLimit)
                        {
                            all.Append(next.Content.ToString());
                            item = next;
                            nodes++;
                        }
                        text = all.ToString();
                    }
                    message.Literal(text, target, inLink);
                    break;
                case LineBreakInline:
                    target.Add(new LineBreak());
                    break;
                case CodeInline code:
                    target.Add(new Run { Text = code.Content, FontFamily = Mono });
                    break;
                case TaskList task when !Chat:
                    target.Add(new Run { Text = task.Checked ? "☑ " : "☐ " });
                    break;
                case EmphasisInline emphasis:
                    Span span = emphasis.DelimiterChar == '~' ? new Span
                    {
                        TextDecorations = TextDecorations.Strikethrough
                    }
                        : emphasis.DelimiterCount >= 2 ? new Bold() : new Italic();
                    Inlines(emphasis, span.Inlines, images, depth + 1, inLink);
                    target.Add(span);
                    break;
                case LinkInline { IsImage: true } image when article is not null:
                    if (article.Picture(image.Url) is { } picture)
                        images.Children.Add(picture);
                    else target.Add(new Run { Text = Alt(image) });
                    break;
                case LinkInline { IsImage: false } link when Link(link.Url) is { } hyperlink:
                    Inlines(link, hyperlink.Inlines, images, depth + 1, true);
                    target.Add(hyperlink);
                    break;
                case AutolinkInline auto when Link(auto.Url, true) is { } direct:
                    direct.Inlines.Add(new Run { Text = auto.Url });
                    target.Add(direct);
                    break;
                case AutolinkInline auto when Chat:
                    target.Add(new Run { Text = auto.Url });
                    break;
                case ContainerInline container:
                    Inlines(container, target, images, depth + 1, inLink);
                    break;
                default:
                    target.Add(new Run { Text = item.ToString() ?? "" });
                    break;
            }
        }
    }
}
