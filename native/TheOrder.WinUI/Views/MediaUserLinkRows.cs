using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TheOrder.Application;

namespace TheOrder.WinUI.Views;

// AniList keeps its restore button below the choices. Music keeps it in Sources.
internal sealed class MediaUserLinkRows(Expander host, Func<MediaUserLink, Task> open,
    Func<MediaIdentityReference, Task> remove, bool music, Button? restore = null)
{
    private readonly StackPanel rows = new() { Spacing = 10 };
    private readonly List<Button> buttons = [];
    private MediaUserLink[]? shown;
    private bool enabled;

    public void Show(MediaUserLinks? links, bool canLoad)
    {
        var items = links?.Items ?? Array.Empty<MediaUserLink>();
        if (!ReferenceEquals(items, shown))
        {
            rows.Children.Clear();
            buttons.Clear();
            foreach (var link in items) Add(link);
            if (restore is not null) rows.Children.Add(restore);
            if (host.Content is null) host.Content = rows;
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
        row.Children.Add(MediaDetailControls.Text(14, link.Title));
        row.Children.Add(MediaDetailControls.Text(12, $"{link.Target.Provider} · {link.Target.Resource} · {link.Target.Id} · {kind}"));
        if (!music && link.Note.Length > 0) row.Children.Add(MediaDetailControls.Text(12, link.Note));
        var commands = music ? new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 }
            : new TagFlowPanel { HorizontalSpacing = 12, VerticalSpacing = 10, MaximumItemWidth = 400, CenterInlineItems = false };
        var view = MediaDetailControls.Button(pending ? "重试查看" : music ? "查看发行版" : "查看作品");
        var unlink = MediaDetailControls.Button("移除关联");
        if (!music) AutomationProperties.SetAutomationId(view, "AniListUserLink-" + link.Target.Id);
        view.Click += async (_, _) => await open(link);
        unlink.Click += async (_, _) => await remove(link.Target);
        buttons.Add(view);
        buttons.Add(unlink);
        commands.Children.Add(view);
        commands.Children.Add(unlink);
        row.Children.Add(commands);
        rows.Children.Add(row);
    }
}
