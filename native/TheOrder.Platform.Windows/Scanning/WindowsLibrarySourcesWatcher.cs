using System.Collections.Concurrent;

namespace TheOrder.Platform.Windows;

public sealed class WindowsLibrarySourcesWatcher(LibrarySourcesService sources) : IDisposable
{
    private readonly ConcurrentDictionary<string, FileSystemWatcher> watchers = new();

    public void Refresh()
    {
        var roots = sources.Sources;
        if (roots.IsEmpty && watchers.IsEmpty) return;
        foreach (var pair in watchers)
            if (!roots.Any(x => x.Watch && x.Id == pair.Key)) Remove(pair);
        foreach (var root in roots)
        {
            if (!root.Watch || watchers.ContainsKey(root.Id)) continue;
            FileSystemWatcher? watch = null;
            try
            {
                watch = new(root.Root.StoredPath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite,
                    InternalBufferSize = 16384
                };
                void Changed(object sender, FileSystemEventArgs e) => sources.Changed(root.Id);
                watch.Created += Changed;
                watch.Deleted += Changed;
                watch.Renamed += Changed;
                watch.Changed += Changed;
                watch.Error += (_, _) =>
                {
                    if (Remove(new(root.Id, watch))) sources.Changed(root.Id);
                };
                if (!watchers.TryAdd(root.Id, watch))
                {
                    watch.Dispose();
                    continue;
                }
                watch.EnableRaisingEvents = true;
                sources.Changed(root.Id, reconnected: true);
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception)
            {
                if (watch is not null) Remove(new(root.Id, watch));
            }
        }
    }

    private bool Remove(KeyValuePair<string, FileSystemWatcher> pair)
    {
        if (!watchers.TryRemove(pair)) return false;
        pair.Value.Dispose();
        return true;
    }

    public void Dispose() { foreach (var pair in watchers) Remove(pair); }
}
