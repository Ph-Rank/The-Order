using System.Text.Json;
using System.Text.Json.Serialization;
using TheOrder.Domain;
using static TheOrder.Application.INextMoePersonalApi;

namespace TheOrder.Platform.Windows;

public sealed class WindowsPersonalSyncStore(NativeConfiguration configuration) : IPersonalSyncStore
{
    private sealed record Envelope(int Schema, Guid ProfileId, Guid StoreId, string WindowsUser,
        AccountSyncState State);

    private static string WindowsUser()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new OnlineException(OnlineFailure.CredentialStorage);
    }

    private static readonly JsonSerializerOptions Json = new(ProfileJson.Strict)
    {
        MaxDepth = 32,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly ProfileAccountFile file = ProfileAccountFile.NextMoe(configuration, 8388608);

    private static string FileName(string account, string client)
    {
        if (!Safe(account, 256) || !Safe(client, 256))
            throw new OnlineException(OnlineFailure.InvalidRequest);
        return "native-nextmoe-sync-" + Sha256Hex.Utf8(account + "\n" + client) + ".json";
    }

    public async Task<AccountSyncState?> LoadAsync(string accountId, string clientId, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return await file.ReadAsync(FileName(accountId, clientId), (profile, bytes) =>
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(bytes, Json) ?? throw new JsonException();
            if (envelope.Schema != 2 || envelope.WindowsUser != WindowsUser() ||
                envelope.ProfileId != profile.Manifest.ProfileId
                || envelope.StoreId != profile.Manifest.StoreId || envelope.State is null
                || envelope.State.AccountId != accountId || envelope.State.ClientId != clientId)
                throw new JsonException();
            Validate(envelope.State);
            return envelope.State;
        }, cancellation).ConfigureAwait(false);
    }

    public async Task SaveAsync(AccountSyncState state, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Validate(state);
        await file.SaveAsync(FileName(state.AccountId, state.ClientId), profile =>
            JsonSerializer.SerializeToUtf8Bytes(new Envelope(2, profile.Manifest.ProfileId, profile.Manifest.StoreId,
                WindowsUser(), state), Json), cancellation).ConfigureAwait(false);
    }

    private static void Validate(AccountSyncState state)
    {
        if (state is null || !Safe(state.AccountId, 256) || !Safe(state.ClientId, 256) ||
            state.Settings?.Valid() != true
            || !Unique(state.Works, MaxRecords, x => x.EntryId, ValidCheckpoint)
            || !Unique(state.Folders, MaxFolders, x => x.FolderId, ValidFolder)
            || !Unique(state.Imported, MaxRecords, x => x.WorkId, x => CatalogIds.IsNextMoe(x.WorkId) && x.Minutes is not < 0
                && x.Rating is null or >= 1 and <= 10 && CloudState(x.State, x.Completion))
            || !Unique(state.Pending, 500, x => x.Id, ValidPending)
            || state.FolderCreations is { } creations && (creations.Length > 1 || creations.Any(x =>
                x is null || !Guid.TryParseExact(x.Id, "D", out _) || !Safe(x.Name, MaxFolderName) ||
                    !Date(x.CreatedAt) || !Members(x.LocalMembers)))
            || state.CatalogRedirect is { } redirect && (!Safe(redirect.EntryId, 200) || !CatalogIds.IsNextMoe(redirect.OldId)
                || !CatalogIds.IsNextMoe(redirect.NewId) || redirect.OldId == redirect.NewId)
            || !NextMoeProtocol.StrictCursor(state.PlaytimeCursor)
            || !NextMoeProtocol.StrictCursor(state.StateCursor)
            || !NextMoeProtocol.StrictCursor(state.RatingCursor)
            || state.LastSuccess is not null && !Date(state.LastSuccess))
            throw new OnlineException(OnlineFailure.CredentialStorageCorrupt);
    }

    private static bool Unique<T>(T[]? rows, int limit, Func<T, string> key, Func<T, bool> valid)
    {
        if (rows is null || rows.Length > limit) return false;
        var seen = new HashSet<string>(rows.Length, StringComparer.Ordinal);
        foreach (var row in rows)
            if (row is null || !valid(row) || !seen.Add(key(row))) return false;
        return true;
    }

    private static bool ValidCheckpoint(SyncWorkCheckpoint x) =>
        Safe(x.EntryId, 200) && CatalogIds.IsNextMoe(x.WorkId) && x.LocalSeconds >= 0 && x.CloudMinutes is not < 0
        && x.AgreedMinutes is not < 0 && x.CarriedSeconds is >= 0 and <= 59 && x.SessionIds is { Length: <= 100000 }
        && x.SessionIds.All(s => Safe(s, 200)) && Date(x.UpdatedAt) && TheOrder.Domain.GameProgress.Valid(x.LocalState)
            && CloudState(x.CloudState, x.Completion);

    private static bool Members(string[]? values) =>
        values is { Length: <= MaxFolderItems } && values.All(CatalogIds.IsNextMoe);

    private static bool ValidFolder(SyncFolderMapping x) => CatalogIds.IsNextMoe(x.FolderId) &&
        Safe(x.LocalCollectionId, 200) && Safe(x.Name, MaxFolderName)
        && Members(x.Members) && Members(x.CloudBaseline) && NextMoeProtocol.StrictCursor(x.Cursor)
            && (x.UpdatedAt is null || Date(x.UpdatedAt));

    private static bool ValidPending(PendingPersonalWrite x) =>
        Guid.TryParseExact(x.Id, "D", out _) && Date(x.CreatedAt) && x.Items is { Length: > 0 and <= MaxWriteBatch }
        && x.Before is { } before && before.Length == x.Items.Length && x.Items.All(y => Write(y, x.Kind, false))
        && before.All(y => Write(y, x.Kind, true)) && x.Items.Select(y => y.WorkId).Distinct().Count() == x.Items.Length
        && before.Select(y => y.WorkId).ToHashSet(StringComparer.Ordinal).SetEquals(x.Items.Select(y => y.WorkId))
        && (x.Origins is not { } origins || origins.Length == x.Items.Length &&
            origins.All(y => y is { LocalSeconds: >= 0 }
            && (y.EntryId is null ? x.Kind == PersonalSyncKind.Folder : Safe(y.EntryId, 200))))
        && (x.Kind != PersonalSyncKind.Folder || CatalogIds.IsNextMoe(x.FolderId));

    private static bool Safe(string? value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length > max) return false;
        foreach (var ch in value)
            if (char.IsControl(ch)) return false;
        return true;
    }

    private static bool Date(string value) => value is { Length: > 0 and <= 40 } &&
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out _);

    private static bool CloudState(string? value, string? completion) => value is null
        ? completion is null
        : CloudWorkState.Valid(value, completion);

    private static bool Write(PersonalWrite? value, PersonalSyncKind kind, bool before) =>
        value is not null && CatalogIds.IsNextMoe(value.WorkId) && (kind switch
        {
            PersonalSyncKind.Playtime => before
                ? value.Minutes is null or >= 0
                : value.Minutes is >= 0 and <= MaxWrittenMinutes,
            PersonalSyncKind.State => CloudState(value.State, value.Completion) && (before || value.State is not null),
            PersonalSyncKind.Folder => true,
            _ => false
        });
}
