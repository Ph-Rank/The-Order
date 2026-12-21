using TheOrder.Domain;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

// One visit owns its controls, shelf snapshot and continuation history.
// Navigating to a new entity discards all three together.
internal sealed class CatalogEntityResults(CatalogEntityRef entity, CatalogShelfMembership? shelf,
    Func<CatalogEntityRef, Task> open)
{
    private const int Limit = 500;
    private readonly bool characters = entity.Kind == CatalogEntityKind.Trait;
    private readonly HashSet<string> cursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> displayed = new(StringComparer.Ordinal);
    private readonly TagFlowPanel results = new();
    private readonly ScrollPageFooter footer = new();
    private ShelfGroup? owned, outside;
    private string? next;

    internal bool CanLoadMore => next is not null;

    internal object? ShelfEvidence => shelf is null ? null : new
    {
        loaded = displayed.Count,
        inShelf = owned?.Cards.Children.Count ?? 0,
        outside = results.Children.Count,
        more = CanLoadMore,
        inShelfWorkIds = displayed.Where(row => row.Value).Select(row => row.Key).ToArray(),
        outsideWorkIds = displayed.Where(row => !row.Value).Select(row => row.Key).ToArray()
    };

    internal void Attach(StackPanel body, Func<Task> loadNext)
    {
        if (shelf is null)
        {
            body.Children.Add(MediaDetailControls.Text(20, UiText.Get(characters ? "相关角色" : "相关作品")));
            body.Children.Add(results);
        }
        else
        {
            owned = new(new TagFlowPanel());
            outside = new(results);
            body.Children.Add(owned.Panel);
            body.Children.Add(outside.Panel);
            UpdateShelfGroups();
        }
        footer.LoadNext = loadNext;
        body.Children.Add(footer);
    }

    internal void Stop()
    {
        footer.LoadNext = null;
        footer.Update(null);
    }

    internal async Task AppendAsync(CatalogViews views, CatalogSelection selection, CancellationToken token)
    {
        var cursor = next;
        string? continuation;
        if (characters)
        {
            var page = await views.Browse.TraitCharactersAsync(entity.Id, cursor, token);
            if (!selection.Accepts(token)) return;
            foreach (var item in page.Items)
                Add(CatalogLanguage.Project(item), null);
            continuation = page.NextCursor;
        }
        else
        {
            var page = await views.Browse.EntityWorksAsync(entity.Kind, entity.Id, cursor, token);
            if (!selection.Accepts(token)) return;
            foreach (var work in page.Works)
            {
                var name = work.Presentation is null ? work.Title : CatalogLanguage.Title(work);
                Add(new(CatalogEntityKind.Work, work.Id, name), work);
            }
            continuation = page.NextCursor;
        }

        // Advance only after accepting a page. A failed continuation remains retryable.
        next = displayed.Count < Limit && continuation is not null && cursors.Add(continuation) ? continuation : null;
        footer.Update(next);
        UpdateShelfGroups();
    }

    internal void ShowStatus(StackPanel body, TextBlock message)
    {
        if (shelf is not null)
            message.Text = UiText.Format($"已加载 {displayed.Count} 部相关作品");
        else if (displayed.Count == 0 && next is null)
            body.Children.Add(new TextBlock { Text = UiText.Get(characters ? "此项尚未收录关联角色。" : "此项尚未收录关联作品。") });
    }

    private void Add(CatalogEntityRef item, WorkMetadata? work)
    {
        if (displayed.Count >= Limit) return;
        bool inShelf = work is not null && shelf?.Contains(work) == true;
        if (!displayed.TryAdd(item.Id, inShelf)) return;
        var cover = work is null
            ? ImageAddress.Remote(item.ImageUrl, "character")
            : ImageAddress.Remote(work.CoverUrl, work.FetchedAt);
        var width = characters ? 122 : 150;
        var card = new StackPanel { Width = width, Spacing = 8 };
        card.Children.Add(MediaDetailControls.CoverFrame(new CoverPresenter
        {
            FallbackGlyph = characters ? "\uE77B" : null,
            SourceKey = cover,
            Width = width - 2,
            Height = characters ? 144 : 200,
            PreserveEntireImage = characters
        }));
        card.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2
        });
        var button = new Button
        {
            Content = card,
            CornerRadius = new(8),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Margin = characters ? new(0, 0, 12, 16) : new(0, 0, 16, 20)
        };
        button.Click += async (_, _) => await open(item);
        var grid = inShelf ? owned!.Cards : results;
        grid.Children.Add(button);
        if (next is not null) InteractionMotion.RevealContent(button, .7f);
    }

    private void UpdateShelfGroups()
    {
        if (owned is null || outside is null) return;
        owned.Update(UiText.Format($"已在书架 · {owned.Count}"),
            UiText.Get(next is null ? "已加载的相关作品中没有已入库作品。" : "目前已载入的结果中没有已入库作品。"));
        outside.Update(UiText.Format($"未在书架 · {outside.Count}"),
            UiText.Get(next is null ? "已加载的相关作品均已在书架。" : "目前已载入的作品均已在书架。"));
    }

    private sealed class ShelfGroup
    {
        private readonly TextBlock heading = MediaDetailControls.Text(20);
        private readonly TextBlock empty = new() { TextWrapping = TextWrapping.Wrap };
        public TagFlowPanel Cards { get; }
        public StackPanel Panel { get; }
        public int Count => Cards.Children.Count;

        public ShelfGroup(TagFlowPanel cards)
        {
            Cards = cards;
            Panel = new StackPanel { Spacing = 12, Children = { heading, empty, cards } };
        }

        public void Update(string title, string hint)
        {
            heading.Text = title;
            empty.Text = hint;
            empty.Visibility = Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
