using TheOrder.Domain;
using TheOrder.Platform.Windows;

namespace TheOrder.WinUI;

public sealed partial class MainWindow
{
    private readonly WindowsBackgroundAudio backgroundAudio = new();
    private Task audioOperation = Task.CompletedTask;
    private DateTimeOffset lastAudioCheck;
    private string? recentSignature;
    private LibrarySnapshot? recentSnapshot;
    internal (bool? Ready, string? Failure) JumpListStatus { get; private set; }

    internal void UpdateRecentGames()
    {
        if (Program.Profile is not { } profile || library.CurrentSnapshot is not { } snapshot)
            return;
        // Isolated workloads can keep their synthetic entries out of the Windows user's Jump List.
        if (testPanel?.Performance is not null || (profile.Manifest.ProfileKind == NativeProfileKind.Test
            && Program.Flag("SKIP_TEST_JUMP_LIST")))
            return;
        if (ReferenceEquals(snapshot, recentSnapshot)) return;
        var rows = RecentGameActivation.Recent(snapshot.Entries);
        var signature = string.Join('|', rows.Select(e => e.Id + ":" + e.LastPlayedAt + ":" + e.Name));
        recentSnapshot = snapshot;
        if (signature == recentSignature) return;
        try
        {
            WindowsRecentGames.Update(profile, rows);
            JumpListStatus = (true, null);
        }
        catch (Exception e)
        {
            JumpListStatus = (false, e.GetType().Name);
        } // Shell policy failure cannot block the bookshelf.
        recentSignature = signature;
    }

    internal async Task ActivateRecentGameAsync(RecentGameActivation request)
    {
        if (!await startupFinished.Task) return;
        if (Stopping || CommandsBlocked || !startupReady || Program.Profile is not { } profile
            || !request.Matches(profile.Manifest.ProfileId, profile.Manifest.StoreId,
                profile.Manifest.ProfileKind.ToString(), profile.Root))
            return;
        if (library.CurrentSnapshot?.Find(request.GameId) is not { } entry)
        {
            ShowLifecycleError("此最近游玩项目已移除，请从书架选择其他作品。");
            return;
        }
        if (ActiveDialog is not null || !await ResolveUnsavedAsync()) return;
        await Games.QuickLaunchAsync(entry.Id, entry.Name);
    }

    private void RefreshBackgroundAudio()
    {
        if (testPanel?.Probe.OwnsAudio == true) return; // Only the marked Test audio proof owns this interval.
        if (Stopping || !audioOperation.IsCompleted || DateTimeOffset.UtcNow - lastAudioCheck < TimeSpan.FromSeconds(1))
            return;
        lastAudioCheck = DateTimeOffset.UtcNow;
        var session = Sessions.Session;
        var native = session?.Session?.Native;
        var installation = native is null ? null : Sessions.Library?.Find(native.GameId)
            ?.Installations.FirstOrDefault(i => i.Id == native.InstallationId);
        bool enabled = native?.Lifecycle == SessionLifecycle.Open
            && session?.Tracking is SessionTracking.LaunchScope or SessionTracking.CurrentProcessOnly
            && installation is not null && Settings.LaunchDefaults.Policy.BackgroundMute(installation);
        audioOperation = backgroundAudio.UpdateAsync(enabled ? session?.Current : null);
    }
}
