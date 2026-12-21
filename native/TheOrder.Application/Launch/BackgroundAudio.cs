namespace TheOrder.Application;

public interface IGameAudioChannel : IDisposable
{
    string Id { get; }
    long ExternalChanges { get; }
    // This refers to the retained session object, never to a fresh lookup by PID.
    bool IsOriginalSession { get; }
    bool Muted { get; }

    void SetMuted(bool value);
}

public interface IGameAudioPlatform
{
    bool IsCurrent(ProcessIdentity process);

    bool? IsForeground(ProcessIdentity process);

    // Report each matching session ID before opening an observer. Only new
    // sessions need a lease, including those the user had already muted.
    AudioChannelEnumeration Channels(ProcessIdentity process, Predicate<string> acquire);
}

public readonly record struct AudioChannelEnumeration(IReadOnlyList<IGameAudioChannel> Channels,
    AudioEnumerationStatus Status = AudioEnumerationStatus.Complete);

public enum AudioEnumerationStatus { Complete, Partial, Failed }

// Only mute a confirmed process and restore changes made by this controller.
// A user's mixer adjustment invalidates our restoration ownership.
public sealed class BackgroundAudioController(IGameAudioPlatform platform) : IDisposable
{
    private sealed record Owned(ProcessIdentity Process, IGameAudioChannel Channel, long Version, bool Changed);

    private readonly Dictionary<string, Owned> owned = new(StringComparer.Ordinal);
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);

    private bool Acquire(string id) => seen.Add(id) && !owned.ContainsKey(id);

    public string? Failure { get; private set; }
    public int OwnedCount => owned.Values.Count(item => item.Changed);
    public int ObservedCount => owned.Count;

    public void Update(ProcessIdentity? process, bool enabled)
    {
        Failure = null;
        if (!enabled || process is null || !InBackground(process))
        {
            RestoreAll();
            return;
        }
        foreach (var (id, lease) in owned)
            if (lease.Process != process) Release(id);

        seen.Clear();
        AudioChannelEnumeration batch;
        try
        {
            batch = platform.Channels(process, Acquire);
        }
        catch
        {
            Failure = "AudioUnavailable";
            return;
        }
        // Enumeration can span a foreground switch or process exit, even if
        // every returned ID was known and no new observer was needed.
        if (!InBackground(process))
        {
            foreach (var channel in batch.Channels) channel.Dispose();
            RestoreAll();
            return;
        }
        if (batch.Status != AudioEnumerationStatus.Complete) Failure ??= "AudioUnavailable";
        foreach (var channel in batch.Channels)
        {
            try
            {
                if (owned.Count >= 128)
                {
                    Failure = "AudioCapacity";
                    channel.Dispose();
                    continue;
                }
                if (!platform.IsCurrent(process) || !channel.IsOriginalSession)
                {
                    channel.Dispose();
                    continue;
                }
                var version = channel.ExternalChanges;
                bool changed = !channel.Muted;
                // Own the exact session before mutating: a lost COM reply can
                // still mean success. Never re-mute an external override.
                owned.Add(channel.Id, new(process, channel, version, changed));
                if (changed)
                {
                    try
                    {
                        channel.SetMuted(true);
                    }
                    catch
                    {
                        Failure = "AudioUnavailable";
                        Release(channel.Id);
                    }
                }
            }
            catch
            {
                Failure = "AudioUnavailable";
                channel.Dispose();
            }
        }
        // Missing from a partial enumeration is not proof a session disappeared.
        if (batch.Status == AudioEnumerationStatus.Complete)
            foreach (var id in owned.Keys)
                if (!seen.Contains(id)) Release(id);
    }

    private bool InBackground(ProcessIdentity process) => platform.IsCurrent(process) &&
        platform.IsForeground(process) == false;

    private void RestoreAll()
    {
        foreach (var id in owned.Keys) Release(id);
        seen.Clear();
    }

    private void Release(string key)
    {
        var item = owned[key];
        try
        {
            // A process can exit while its rendering session's mute setting persists.
            // Restore only our retained exact session, even after that process exits.
            // Never enumerate a replacement process with a reused PID to restore it.
            if (item.Changed && item.Channel.ExternalChanges == item.Version && item.Channel.IsOriginalSession &&
                item.Channel.Muted)
                item.Channel.SetMuted(false);
            owned.Remove(key);
            item.Channel.Dispose();
        }
        catch
        {
            Failure = "AudioRestoreFailed";
        } // Retain ownership for the next bounded retry.
    }

    public void Dispose()
    {
        Failure = null;
        for (int attempt = 0; attempt < 3 && owned.Count > 0; attempt++) RestoreAll();
        Failure = owned.Count > 0 ? "AudioRestoreFailed" : null;
        foreach (var item in owned.Values) try
            {
                item.Channel.Dispose();
            }
            catch { }
        owned.Clear();
    }
}
