using System.Collections.Immutable;
using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

// AniList keeps its restore button below the choices. Music keeps it in Sources.
internal sealed class MediaUserLinkRows(Func<MediaUserLink, Task> open, Func<MediaIdentityReference, Task> remove,
    Func<Task> restoreAutomatic, bool music)
{
    public SmoothExpander Host { get; } = Expand("我的关联与待核验选择");

    public Button Restore { get; } = Button("恢复自动选择", async (_, _) => await restoreAutomatic(),
        music ? "MusicAlbumRestoreAutomatic" : "AniListRestoreAutomatic");

    private readonly StackPanel rows = new() { Spacing = 10 };
    private readonly List<Button> buttons = [];
    private ImmutableArray<MediaUserLink> shown;
    private bool enabled;

    public void Show(MediaUserLinks? links, bool canLoad, bool canRestore, bool atSource = true)
    {
        var items = links?.Items ?? [];
        Restore.Visibility = VisibilityFor.When(canRestore);
        Restore.IsEnabled = canRestore;
        Host.Visibility = VisibilityFor.When(atSource && (items.Length > 0 || !music && canRestore));
        if (items != shown)
        {
            rows.Children.Clear();
            buttons.Clear();
            foreach (var link in items) Add(link);
            if (!music) rows.Children.Add(Restore);
            if (Host.Content is null) Host.Content = rows;
            shown = items;
        }
        else if (enabled == canLoad) return;

        enabled = canLoad;
        foreach (var button in buttons) button.IsEnabled = canLoad;
    }

    private void Add(MediaUserLink link)
    {
        var pending = link.State == MediaUserLinkState.Pending;
        var kind = pending ? "待核验（不融合资料）" : music ? "相关发行版 → 独立资料" : "相关作品 → 独立条目";
        var row = new StackPanel { Spacing = 5 };
        row.Children.Add(Text(14, link.Title));
        row.Children.Add(Text(12, $"{link.Target.Provider} · {link.Target.Resource} · {link.Target.Id} · {kind}"));
        if (!music && link.Note.Length > 0) row.Children.Add(Text(12, link.Note));
        var commands = music ? new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 }
            : new TagFlowPanel
            {
                HorizontalSpacing = 12,
                VerticalSpacing = 10,
                MaximumItemWidth = 400,
                CenterInlineItems = false
            };
        var view = Button(pending ? "重试查看" : music ? "查看发行版" : "查看作品",
            async (_, _) => await open(link), music ? null : "AniListUserLink-" + link.Target.Id);
        var unlink = Button("移除关联", async (_, _) => await remove(link.Target));
        buttons.Add(view);
        buttons.Add(unlink);
        commands.Children.Add(view);
        commands.Children.Add(unlink);
        row.Children.Add(commands);
        rows.Children.Add(row);
    }
}
