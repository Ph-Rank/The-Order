using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using TheOrder.Application;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;

public sealed partial class MainWindow
{
    // Enabled only by the isolated window workload, over its final navigation.
    private sealed class CoverOwnershipTrace(MainWindow window)
    {
        private readonly Stopwatch clock = new();
        private readonly Dictionary<DependencyObject, int> identities = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(int Presenter, long Lease), CancellationTokenRegistration> pending = [];
        internal List<object> Events { get; } = [];

        internal void Begin()
        {
            if (clock.IsRunning) return;
            clock.Start();
            CoverPresenter.ObserveLoad = OnLoad;
        }

        internal void Stop()
        {
            CoverPresenter.ObserveLoad = null;
            foreach (var registration in pending.Values) registration.Dispose();
            pending.Clear();
        }

        internal void Mark(string stage) => Events.Add(new { ms = clock.Elapsed.TotalMilliseconds, stage,
            page = window.ViewModel.Page.ToString(), generation = window.pageSwapCount, images = window.images.Metrics });

        private int Id(DependencyObject instance)
        {
            if (!identities.TryGetValue(instance, out var id))
                identities.Add(instance, id = identities.Count + 1);
            return id;
        }

        private void OnLoad(CoverPresenter cover, string key, int edge, long lease, CancellationToken token, bool? painted)
        {
            SelectorItem? container = null;
            Page? page = null;
            for (DependencyObject? node = cover; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                container ??= node as SelectorItem;
                if (node is Page owner) { page = owner; break; }
            }
            var item = container?.Content as GameSummary;
            int presenter = Id(cover);
            if (painted is null)
                pending.Add((presenter, lease), token.Register(() => Events.Add(new { ms = clock.Elapsed.TotalMilliseconds,
                    stage = "cancel", presenter, lease, key, edge, generation = window.pageSwapCount })));
            else if (pending.Remove((presenter, lease), out var registration))
                registration.Dispose();
            Events.Add(new { ms = clock.Elapsed.TotalMilliseconds, stage = painted is null ? "start" : "complete", key, edge, lease, painted,
                presenter, cancelled = token.IsCancellationRequested, loaded = cover.IsLoaded, sourceKey = cover.SourceKey,
                container = container is null ? (int?)null : Id(container), item = item?.Id, itemKey = item?.CoverKey,
                owner = page?.GetType().Name, currentPage = window.ViewModel.Page.ToString(), generation = window.pageSwapCount });
        }
    }
}
