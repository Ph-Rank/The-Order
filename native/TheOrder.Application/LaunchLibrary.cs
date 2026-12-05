using TheOrder.Application;
namespace TheOrder.Application;

public sealed partial class TransactionalLibrary : ILaunchLibrary
{
    private bool CurrentLaunch(GameLaunchIdentity identity, string installationId, bool requireInstallation = true) =>
        identity.Epoch == epoch && lifecycles.TryGetValue(identity.GameId, out var life) && life.LaunchIncarnation == identity.Incarnation
        && (!requireInstallation || current.Entries[life.Index].Installations.Any(i => i.Id == installationId));

    public Task<LaunchEntry> CaptureLaunchAsync(string id, CancellationToken cancellation = default) => Enqueue(() =>
    {
        var life = CurrentLifecycle(id);
        var entry = current.Entries[life.Index];
        return Task.FromResult(new LaunchEntry(new(epoch, life.LaunchIncarnation, id), entry.Installations, entry.PreferredInstallationId));
    }, cancellation);

    public Task<T> WithLaunchAdmissionAsync<T>(GameLaunchIdentity identity, string installationId, Func<T> create, CancellationToken cancellation = default)
        => Enqueue(() =>
        {
            if (!CurrentLaunch(identity, installationId))
                throw new LaunchValidationException(LaunchOutcome.StaleInstallation, UiText.Get("作品或安装关系已失效，请重新打开详情。"));
            cancellation.ThrowIfCancellationRequested();
            // No library mutation or playtime side effect. Once creation succeeds cancellation cannot undo it.
            return Task.FromResult(create());
        }, cancellation);
}

public sealed partial class OfflineLibraryClient : ILaunchLibrary
{
    Task<LaunchEntry> ILaunchLibrary.CaptureLaunchAsync(string id, CancellationToken cancellation) => Required().CaptureLaunchAsync(id, cancellation);
    Task<T> ILaunchLibrary.WithLaunchAdmissionAsync<T>(GameLaunchIdentity identity, string installationId, Func<T> create, CancellationToken cancellation)
        => Required().WithLaunchAdmissionAsync(identity, installationId, create, cancellation);
}
