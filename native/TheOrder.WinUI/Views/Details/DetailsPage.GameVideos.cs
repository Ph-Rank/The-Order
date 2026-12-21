namespace TheOrder.WinUI.Views;

public sealed partial class DetailsPage
{
    private readonly GameVideoView gameVideos;

    private void SynchronizeGameVideos(GameDetails? detail)
    {
        GameVideoSource? source = null;
        if (detail is not null && !ViewModel.IsDetailsLoading)
        {
            var entry = views.Library?.Find(detail.Id);
            source = entry is null
                ? GameVideoSource.From(detail.Id, detail.Metadata)
                : GameVideoSource.FromEntry(entry, detail.Metadata);
        }
        if (source is { Title.Length: 0 })
            source = source.SteamId is not null || source.ExplicitIds.Length > 0
                ? source with { Title = "游戏影像" }
                : null;
        gameVideos.SetSource(source);
    }

    internal Task ProbeGameVideoForFixtureAsync() => gameVideos.ProbeForFixtureAsync();

    internal object? GameVideoEvidence => gameVideos.Evidence;

    internal void SuspendGameVideos()
    {
        gameVideos.Suspend();
        browser.SuspendGameVideos();
    }
}
