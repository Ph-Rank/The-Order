namespace TheOrder.Application;

// A resume requires a unique recoverable record, the same installation and
// a live process from the same boot. A reservation survives stopping the timer:
// starting another game requires separate proof that the old process ended.
internal sealed class SessionResumption(TransactionalLibrary library, IFilesystemIdentity filesystem,
    IGameProcessPlatform platform, ISessionRecoveryTokens tokens)
{
    private SessionRecoveryIdentity? reservation;

    internal ProcessPresence RecheckReservation()
    {
        if (reservation is null) return ProcessPresence.Inactive;
        var presence = Presence(reservation);
        if (presence == ProcessPresence.Inactive) reservation = null;
        return presence;
    }

    private ProcessPresence Presence(SessionRecoveryIdentity reservation)
    {
        var identity = reservation.Process;
        try
        {
            using (var observed = platform.Attach(identity))
            {
                if (observed is not null)
                {
                    var value = observed.Query();
                    if (value.Identity != identity) return ProcessPresence.Unknown;
                    if (value.State == ProcessTrackingState.Exited) return ProcessPresence.Inactive;
                    if (!value.IsRunning()) return ProcessPresence.Unknown;
                    if (!ValidateInstallation(reservation.GameId, reservation.InstallationId,
                        reservation.Folder, reservation.Executable, reservation.WorkingDirectory))
                        return ProcessPresence.Unknown;
                    return ProcessPresence.Active;
                }
            }
            // Attach may fail for a reused PID or an inaccessible/changed image. Only a positive
            // generation/exit proof releases ownership; PID+creation alone never proves Active here.
            return platform.RevalidateExternal(identity) == ProcessPresence.Inactive
                ? ProcessPresence.Inactive
                : ProcessPresence.Unknown;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            CandidateStaleException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return ProcessPresence.Unknown;
        }
    }

    internal bool ValidateInstallation(LaunchSnapshot origin) => ValidateInstallation(origin.Game.GameId,
        origin.Installation.Id, origin.Folder, origin.Executable, origin.WorkingDirectory);

    private bool ValidateInstallation(string gameId, string installationId, PathObservation folder,
        PathObservation executable, PathObservation workingDirectory)
    {
        try
        {
            // During recovery origin.Installation comes from today's library. Compare against
            // the sealed observations even when the previous location still exists.
            var install = library.Snapshot.Find(gameId)?.Installations.FirstOrDefault(i => i.Id == installationId);
            if (install is null || install.Folder != folder.StoredPath || install.Executable != executable.StoredPath
                || LaunchSelection.WorkingDirectory(install) != workingDirectory.StoredPath)
                return false;
            filesystem.Revalidate(folder);
            filesystem.Revalidate(executable);
            filesystem.Revalidate(workingDirectory);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            CandidateStaleException or InvalidOperationException)
        {
            return false;
        }
    }

    internal void Bind(ActiveSession session)
    {
        string? value = null;
        try
        {
            if (session.Current is { ImageIdentity: not null } current && tokens.BootId is { } boot &&
                ValidateInstallation(session.Launch))
                value = tokens.Seal(new(1, session.Id, session.Native.GameId, session.Native.InstallationId,
                    boot, tokens.ProfileIdentity,
                    current, session.Launch.Folder, session.Launch.Executable, session.Launch.WorkingDirectory));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            // Losing recovery support cannot prevent live timing. Clear any
            // previous token so a later boot cannot attach to an obsolete PID.
        }
        session.ReplaceRecoveryToken(value);
    }

    internal async Task<ActiveSession?> RestoreAsync(LibrarySnapshot baseline, ISessionClock clock)
    {
        // Only one invocation from the primary generation may be resumed. Stop
        // searching on the first ambiguity; invalidation handles all open rows.
        (string GameId, PlaySession Session)? candidate = null;
        foreach (var game in baseline.Entries)
            foreach (var row in game.Sessions)
            {
                if (row.Native is not { IsTerminal: false }) continue;
                if (baseline.Recovery == LibraryRecovery.Backup || candidate is not null)
                {
                    await library.InvalidateSessionRecoveryAsync(baseline.Recovery == LibraryRecovery.Backup
                        ? SessionReason.BackupRecovery : SessionReason.RecoveryInvalid).ConfigureAwait(false);
                    return null;
                }
                candidate = (game.Id, row);
            }
        if (candidate is not { } pending) return null;
        return await ResumeAsync(pending.GameId, pending.Session, clock).ConfigureAwait(false);
    }

    private async Task<ActiveSession?> ResumeAsync(string gameId, PlaySession session, ISessionClock clock)
    {
        var entry = await library.CaptureLaunchAsync(gameId).ConfigureAwait(false);
        var previous = session.Native!;
        var token = ReadToken(previous.RecoveryToken);
        IObservedProcess? process = null;
        try
        {
            var reason = Verify(gameId, entry, session, token, out var origin, out process);
            var next = previous with
            {
                WriterOwner = library.SessionWriterOwner,
                Revision = previous.Revision + 1,
                Lifecycle = reason is null ? SessionLifecycle.Open : SessionLifecycle.Incomplete,
                Reason = reason,
                EndedAtUtc = null,
                RecoveryToken = reason is null ? previous.RecoveryToken : null,
                Recovery = reason is null && previous.Recovery.LastAttemptId != library.SessionWriterOwner
                    ? new(previous.Recovery.Count + 1, library.SessionWriterOwner)
                    : previous.Recovery
            };
            var receipt = await library.CommitSessionAsync(entry.Identity, next.Project(session.Id),
                recover: true, expectedRevision: previous.Revision).ConfigureAwait(false);
            if (reason is not null) return null;

            // Transfer the handle only after the new writer has claimed the exact revision.
            var resumed = new ActiveSession(library, platform, clock, origin!, session.Id,
                receipt.Value.Native!, token!.Process, receipt.Value, process);
            reservation = token;
            process = null;
            return resumed;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private SessionReason? Verify(string gameId, LaunchEntry entry, PlaySession session,
        SessionRecoveryIdentity? token, out LaunchSnapshot? origin, out IObservedProcess? process)
    {
        origin = null;
        process = null;
        try
        {
            var boot = tokens.BootId;
            var install = entry.Installations.FirstOrDefault(i => i.Id == session.Native!.InstallationId);
            if (install is null || token is not
                {
                    Version: 1, Process: { Pid: > 0, CreationFileTime: > 0, ImageIdentity: not null },
                    Folder: not null, Executable: not null, WorkingDirectory: not null
                }
                || token.SessionId != session.Id || token.GameId != gameId ||
                token.InstallationId != install.Id
                || token.ProfileIdentity != tokens.ProfileIdentity)
                return SessionReason.RecoveryUnavailable;
            origin = new(Guid.Parse(session.Id), 0, entry.Identity, install, entry.Preferred,
                token.Folder, token.Executable,
                token.WorkingDirectory, install.WorkingDirectory is not null);
            if (boot is null) return SessionReason.RecoveryUnavailable;
            if (boot != token.BootId) return SessionReason.BootChanged;
            if (!ValidateInstallation(origin)) return SessionReason.RecoveryInvalid;
            process = platform.Attach(token.Process);
            var observed = process?.Query();
            var confirmedBoot = tokens.BootId;
            if (confirmedBoot is null) return SessionReason.RecoveryUnavailable;
            if (confirmedBoot != boot) return SessionReason.BootChanged;
            if (observed?.Identity == token.Process && observed.IsRunning()) return null;
            return observed?.Identity == token.Process && observed.State == ProcessTrackingState.Exited
                || platform.RevalidateExternal(token.Process) == ProcessPresence.Inactive
                ? SessionReason.ProcessGone : SessionReason.RecoveryUnavailable;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or FormatException or System.ComponentModel.Win32Exception)
        {
            return SessionReason.RecoveryInvalid;
        }
    }

    private SessionRecoveryIdentity? ReadToken(string? value)
    {
        try
        {
            return value is null ? null : tokens.Open(value);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or FormatException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
