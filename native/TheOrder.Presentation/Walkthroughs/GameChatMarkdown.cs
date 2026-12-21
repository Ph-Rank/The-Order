using System.Text;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace TheOrder.Presentation;

public static class GameChatMarkdown
{
    public static GameChatLine Format(GameChatLine line)
    {
        if (line.Role != "assistant" || string.IsNullOrWhiteSpace(line.Text)) return line;
        var input = line.Text.Replace("\0", "");
        bool shortened = input.Length > GameChatWire.MaxMessageCharacters - 50;
        input = MediaFields.Prefix(input, GameChatWire.MaxMessageCharacters - 50);
        try
        {
            var rendered = new Projection();
            rendered.Blocks(MarkdownContent.Parse(input), 0);
            if (shortened || rendered.Limited)
                rendered.Append(GameChatWire.ContinuationNotice);
            return rendered.Text.Length == 0 ? line : line with
            {
                Text = rendered.Text.ToString(),
                Styles = rendered.Styles.ToArray()
            };
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return line;
        }
    }

    private sealed class Projection
    {
        internal StringBuilder Text { get; } = new();
        internal List<GameChatSpan> Styles { get; } = [];
        private int bytes, nodes;

        internal bool Limited => nodes > 4096 || Text.Length >= GameChatWire.MaxMessageCharacters - 30;

        internal void Append(string value, GameChatStyle style = 0)
        {
            var text = MediaFields.Prefix(value.AsSpan(), GameChatWire.MaxMessageCharacters - Text.Length);
            if (text.IsEmpty) return;
            int length = Encoding.UTF8.GetByteCount(text);
            Text.Append(text);
            if (style != 0)
            {
                if (Styles.Count > 0 && Styles[^1] is { } last && last.Style == style &&
                    last.Offset + last.Length == bytes)
                    Styles[^1] = last with { Length = last.Length + length };
                else if (Styles.Count < GameChatWire.MaxSpans) Styles.Add(new(bytes, length, style));
            }
            bytes += length;
        }

        internal void Blocks(ContainerBlock container, int depth, GameChatStyle style = 0)
        {
            var separator = container is ListItemBlock or QuoteBlock ? "\n" : "\n\n";
            for (int i = 0; i < container.Count && !Limited; i++)
            {
                if (i != 0) Append(separator);
                if (container is QuoteBlock) Append("│ ");
                var child = container[i];
                int nested = container is ListItemBlock && child is ListBlock ? depth + 1 : depth;
                Block(child, nested, style);
            }
        }

        private void Block(Block block, int depth, GameChatStyle style)
        {
            if (++nodes > 4096 || depth > 16) return;
            switch (block)
            {
                case HeadingBlock heading:
                    Inlines(heading.Inline, style | GameChatStyle.Heading | GameChatStyle.Bold, 0);
                    break;
                case CodeBlock code:
                    Append(code.Lines.ToString().Replace("\t", "    "), style | GameChatStyle.Code);
                    break;
                case ListBlock list:
                    int index = int.TryParse(list.OrderedStart, out int start) ? start : 1;
                    for (int i = 0; i < list.Count && !Limited; i++)
                    {
                        if (list[i] is not ListItemBlock item) continue;
                        if (i != 0) Append("\n");
                        if (depth > 0) Append(new string(' ', depth * 2));
                        Append(list.IsOrdered ? (index++) + ". " : "• ");
                        Blocks(item, depth, style);
                    }
                    break;
                case QuoteBlock quote:
                    Blocks(quote, depth + 1, style | GameChatStyle.Italic);
                    break;
                case Table table:
                    for (int i = 0; i < table.Count && !Limited; i++)
                    {
                        if (table[i] is not TableRow row) continue;
                        if (i != 0) Append("\n");
                        for (int j = 0; j < row.Count && !Limited; j++)
                        {
                            if (row[j] is not TableCell cell) continue;
                            if (j != 0) Append("  │  ");
                            Blocks(cell, depth + 1, row.IsHeader ? style | GameChatStyle.Bold : style);
                        }
                    }
                    break;
                case ThematicBreakBlock:
                    Append("────────");
                    break;
                case LeafBlock leaf:
                    Inlines(leaf.Inline, style, 0);
                    break;
                case ContainerBlock nested:
                    Blocks(nested, depth + 1, style);
                    break;
            }
        }

        private void Inlines(ContainerInline? source, GameChatStyle style, int depth)
        {
            if (depth > 24) return;
            for (var item = source?.FirstChild; item is not null && !Limited; item = item.NextSibling)
            {
                ++nodes;
                switch (item)
                {
                    case LiteralInline literal:
                        Append(literal.Content.ToString(), style);
                        break;
                    case HtmlEntityInline entity:
                        Append(entity.Transcoded.ToString(), style);
                        break;
                    case LineBreakInline:
                        Append("\n");
                        break;
                    case CodeInline code:
                        Append(code.Content, style | GameChatStyle.Code);
                        break;
                    case TaskList task:
                        Append(task.Checked ? "☑ " : "☐ ", style);
                        break;
                    case EmphasisInline emphasis:
                        var flag = emphasis.DelimiterChar == '~' ? GameChatStyle.Strike
                            : emphasis.DelimiterCount >= 2 ? GameChatStyle.Bold : GameChatStyle.Italic;
                        Inlines(emphasis, style | flag, depth + 1);
                        break;
                    case LinkInline link:
                        var url = link.IsImage ? null : MarkdownContent.ResolveLink(link.Url);
                        int begin = Text.Length;
                        Inlines(link, url is null ? style : style | GameChatStyle.Link, depth + 1);
                        if (url is not null && !Text.ToString(begin, Text.Length - begin)
                            .Equals(url, StringComparison.Ordinal))
                            Append(begin == Text.Length ? url : " (" + url + ")", style | GameChatStyle.Link);
                        break;
                    case AutolinkInline auto:
                        Append(auto.Url, MarkdownContent.AllowedLink(auto.Url) ? style | GameChatStyle.Link : style);
                        break;
                    case ContainerInline nested:
                        Inlines(nested, style, depth + 1);
                        break;
                    default:
                        Append(item.ToString() ?? "", style);
                        break;
                }
            }
        }
    }
}
