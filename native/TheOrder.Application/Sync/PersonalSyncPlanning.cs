using static TheOrder.Application.INextMoePersonalApi;

namespace TheOrder.Application;

// Pure, inspectable three-way decisions. Scores/titles are never identity inputs.
public static class PersonalSyncPlanning
{
    internal static ImmutableArray<PersonalSyncRow> BuildRows(PersonalSyncSettings settings, AccountSyncState state,
        LibrarySnapshot snapshot, NextMoePersonalSnapshot cloud, TimeProvider clock, CancellationToken token)
    {
        var rows = ImmutableArray.CreateBuilder<PersonalSyncRow>();
        var checkpoints = state.Works.ToLookup(x => (x.EntryId, x.WorkId));
        var importedFacts = state.Imported.ToLookup(x => x.WorkId, StringComparer.Ordinal);
        var linked = snapshot.NextMoeOwners;
        foreach (var entry in snapshot.Entries)
        {
            if (CollectionIdentity.NextMoe(entry) is not { } work)
            {
                if (entry.Metadata is not null
                    && (settings.Playtime != PersonalSyncDirection.Off || settings.State != PersonalSyncDirection.Off ||
                        settings.ReadRatings || settings.Folders != PersonalSyncDirection.Off))
                    rows.Add(new("direct-source:" + entry.Id, PersonalSyncKind.State, entry.Metadata!.Id,
                        entry.Id, entry.Name, "独立资料源", "未关联 NextMoe", true,
                        "先关联 NextMoe 目录中的同一作品，再同步个人记录；现有资料和记录保留。", null, null));
                continue;
            }
            token.ThrowIfCancellationRequested();
            var basis = checkpoints[(entry.Id, work)].SingleOrDefault();
            var imported = importedFacts[work].SingleOrDefault();
            if (linked[work].Count() > 1)
            {
                rows.Add(new("identity:" + entry.Id, PersonalSyncKind.State, work, entry.Id, entry.Name,
                    "重复关联", "需要核对", true,
                    "本地有多个条目关联同一作品，请先合并或明确处理；不会自动上传。", null, null));
                continue;
            }
            if (settings.Playtime != PersonalSyncDirection.Off)
                rows.Add(Time(entry, cloud.Times.GetValueOrDefault(work)?.Minutes,
                    basis?.AgreedMinutes is null ? null : basis, imported, settings.Playtime, clock));
            if (settings.State != PersonalSyncDirection.Off)
                rows.Add(State(entry, cloud.States.GetValueOrDefault(work),
                    basis?.CloudState is null ? null : basis, settings.State));
            if (settings.ReadRatings && cloud.Ratings.GetValueOrDefault(work) is { } rating)
                rows.Add(new("rating:" + entry.Id, PersonalSyncKind.Rating, work, entry.Id, entry.Name,
                    entry.PersonalRating?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "未评分",
                    rating.Overall.ToString(), false,
                    "云端整数评分保存为独立来源；本地 0 分或小数评分保持原值，评分不会上传。", null,
                    new(work, Rating: rating.Overall, FetchedAt: rating.UpdatedAt)));
        }

        if (settings.Folders != PersonalSyncDirection.Off)
            foreach (var folder in state.Folders) AddFolderRows(rows, folder, cloud, linked, clock);

        return rows.ToImmutable();
    }

    private static void AddFolderRows(ImmutableArray<PersonalSyncRow>.Builder rows, SyncFolderMapping folder,
        NextMoePersonalSnapshot cloud, ILookup<string?, LibraryEntry> linked, TimeProvider clock)
    {
        if (!cloud.Members.TryGetValue(folder.FolderId, out var remote))
        {
            rows.Add(new("missing-folder:" + folder.FolderId, PersonalSyncKind.Folder, "0",
                null, folder.Name, "已设置本地映射", "云端收藏夹不存在", true,
                "原收藏夹已删除或不可访问，请重新选择收藏夹。不会删除本地成员。", null, null, FolderId: folder.FolderId));
            return;
        }

        var local = folder.Members.ToHashSet(StringComparer.Ordinal);
        var baseline = folder.CloudBaseline.ToHashSet(StringComparer.Ordinal);
        foreach (var work in local.Union(remote).Order(StringComparer.Ordinal))
        {
            var inLocalFolder = local.Contains(work);
            if (inLocalFolder == remote.Contains(work)) continue;
            var owners = linked[work];
            if (owners.Count() > 1) continue; // Already reported per local owner.
            var entry = owners.FirstOrDefault();

            // Exactly one side has the work. A previously shared member may
            // have been deleted. Offer both choices and require confirmation.
            var removal = baseline.Contains(work);
            rows.Add(new("folder:" + folder.FolderId + ":" + work, PersonalSyncKind.Folder, work, entry?.Id,
                entry?.Name ?? "目录作品 " + work, inLocalFolder ? "在本地同步收藏列表中" : "不在本地同步收藏列表中",
                inLocalFolder ? "不在云端收藏夹中" : "在「" + folder.Name + "」中", removal,
                removal ? "检测到移除；不会自动传播删除。可选择保留成员，移除云端成员需单独明确确认。" : "独立收藏列表映射，不改安装目录、个人分类或标签。",
                Upload: inLocalFolder ? new(work) : null,
                Import: !inLocalFolder || removal ? new(work, FetchedAt: clock.GetUtcNow().ToString("o")) : null,
                FolderId: folder.FolderId, DeleteCloud: removal && !inLocalFolder,
                DeleteLocalMembership: removal && inLocalFolder));
        }
    }

    public static string? CloudStatus(string local) => local == GameProgress.Default ? null
        : CollectionProgress.ForLocal(local)?.NextMoe ?? throw new OnlineException(OnlineFailure.InvalidRequest);

    public static string LocalStatus(string cloud) => CollectionProgress.ForNextMoe(cloud)?.Local
        ?? throw new OnlineException(OnlineFailure.InvalidResponse);

    public static PersonalSyncRow Time(LibraryEntry local, long? remoteMinutes, SyncWorkCheckpoint? basis,
        ImportedPersonalFacts? imported, PersonalSyncDirection direction, TimeProvider? clock = null)
    {
        var work = CollectionIdentity.NextMoe(local) ?? throw new OnlineException(OnlineFailure.InvalidRequest);
        long localSeconds = local.EffectivePlaySeconds;
        long localMinutes = localSeconds / 60;
        long floor = Math.Max(localMinutes, imported?.Minutes ?? 0);
        bool conflict = false;
        string explanation = "累计分钟，不相加；云端导入独立保存，本地会话保留。";
        long upload = floor;
        if (basis is not null)
        {
            bool localChanged = localSeconds != basis.LocalSeconds;
            bool remoteChanged = remoteMinutes != basis.CloudMinutes;
            if (localSeconds < basis.LocalSeconds || (remoteMinutes ?? 0) < (basis.CloudMinutes ?? 0))
            {
                conflict = true;
                explanation = "一侧累计值减少，需要人工核对；不会覆盖较大的已有值。";
            }
            else if (localChanged && remoteChanged && floor != remoteMinutes)
            {
                conflict = true;
                explanation = "本地和云端都发生变化，无法证明两侧新增时长互不重叠。";
            }
            else if (localChanged && !remoteChanged && basis.AgreedMinutes is { } agreed)
            {
                if (IndependentSeconds(local, basis) is { } seconds)
                {
                    upload = checked(agreed + (seconds + basis.CarriedSeconds) / 60);
                    explanation = "云端基线未变，仅追加基线后已稳定保存的新会话；不足一分钟的秒数保留到下次。";
                }
                else
                {
                    conflict = true;
                    explanation = "本地增加值不能完全由基线后的新会话证明，需要选择导入或上传累计值。";
                }
            }
        }
        else if (direction == PersonalSyncDirection.Bidirectional && floor != remoteMinutes &&
            floor > 0 && remoteMinutes > 0)
        {
            conflict = true;
            explanation = "首次同步两侧都有不同累计值；先确认保留哪一侧，不能直接相加。";
        }
        if (upload < (remoteMinutes ?? 0))
        {
            conflict |= direction == PersonalSyncDirection.Upload || direction == PersonalSyncDirection.Bidirectional &&
                floor > 0 && (basis is null || localSeconds != basis.LocalSeconds);
            explanation = "云端累计值较大，只可导入，不会用较小的本地值覆盖。";
        }
        if (upload > MaxWrittenMinutes)
        {
            conflict = true;
            explanation = $"累计值超过官方单次写入上限 {MaxWrittenMinutes.ToString("N0",
                System.Globalization.CultureInfo.InvariantCulture)} 分钟；已保留原记录，不截断上传。";
        }
        var write = upload >= (remoteMinutes ?? 0) && upload <= MaxWrittenMinutes
            ? new PersonalWrite(work, upload)
            : null;
        var read = remoteMinutes is { } minutes ? new ImportedPersonalFacts(work,
            Math.Max(minutes, imported?.Minutes ?? 0), imported?.Rating,
            imported?.State, imported?.Completion, (clock ?? TimeProvider.System).GetUtcNow().ToString("o")) : null;
        bool remoteOnlyChange = basis is not null && localSeconds == basis.LocalSeconds
            && remoteMinutes != basis.CloudMinutes;
        bool firstImport = basis is null && floor == 0;
        var recommended = remoteMinutes is not null && (write is null || remoteOnlyChange || firstImport)
            ? PersonalSyncChoice.Import
            : PersonalSyncChoice.Upload;
        return new("time:" + local.Id, PersonalSyncKind.Playtime, work, local.Id, local.Name,
            $"{floor} 分钟（本地 {localMinutes}）",
            remoteMinutes is null
                ? "尚无记录"
                : $"{remoteMinutes} 分钟", conflict, explanation, write, read, Recommended: recommended);
    }

    public static long? IndependentSeconds(LibraryEntry local, SyncWorkCheckpoint basis)
    {
        if (!DateTimeOffset.TryParse(basis.UpdatedAt, out var at)) return null;
        var known = basis.SessionIds.ToHashSet(StringComparer.Ordinal);
        long seconds = 0;
        foreach (var session in local.Sessions)
        {
            if (known.Contains(session.Id)) continue;
            if (session.Native?.Lifecycle != SessionLifecycle.Completed ||
                session.Native.Reason is not (SessionReason.ExitConfirmed or SessionReason.RecoveredProcessEnded) ||
                !DateTimeOffset.TryParse(session.StartedAt, out var start) || start < at ||
                !DateTimeOffset.TryParse(session.EndedAt, out var end) || end < at)
                return null;
            seconds = checked(seconds + session.Seconds);
        }
        return local.EffectivePlaySeconds - basis.LocalSeconds == seconds ? seconds : null;
    }

    public static PersonalSyncRow State(LibraryEntry local, CloudWorkState? cloud, SyncWorkCheckpoint? basis,
        PersonalSyncDirection direction)
    {
        var work = CollectionIdentity.NextMoe(local) ?? throw new OnlineException(OnlineFailure.InvalidRequest);
        var state = CloudStatus(local.Status);
        bool localChanged = basis is null || local.Status != basis.LocalState;
        bool cloudChanged = basis is null
            ? direction == PersonalSyncDirection.Bidirectional && cloud is not null
            : cloud?.State != basis.CloudState || cloud?.Completion != basis.Completion;
        bool conflict = state is not null && state != cloud?.State && localChanged && cloudChanged;
        var completion = state is "wish" or null ? null : cloud?.Completion;
        var explanation = "安装信息不参与状态转换；不推断通关程度，上传保留已有通关程度。";
        if (state == "wish" && cloud?.Completion is not null && direction != PersonalSyncDirection.Import
            && (direction == PersonalSyncDirection.Upload || localChanged))
        {
            conflict = true;
            explanation = "改为想玩会清除云端通关程度，必须明确选择并确认。";
        }
        var facts = cloud is null
            ? null
            : new ImportedPersonalFacts(work, State: cloud.State, Completion: cloud.Completion,
                FetchedAt: cloud.UpdatedAt);
        var cloudStatus = cloud is null ? null : LocalStatus(cloud.State);
        var importedStatus = cloudStatus is null ? null : GameProgress.Higher(local.Status, cloudStatus);
        if (state is null)
            explanation = "未设置不上传，也不会清除云端记录。导入时按进度优先级保留较高状态。";
        else if (cloudStatus is not null && importedStatus != cloudStatus) explanation += " 导入不会降低当前进度。";
        var recommended = PersonalSyncChoice.Upload;
        if (state is null)
            recommended = cloud is null ? PersonalSyncChoice.Skip : PersonalSyncChoice.Import;
        else if (cloud is not null && !localChanged && cloudChanged)
            recommended = PersonalSyncChoice.Import;

        var display = cloud is null ? "尚无记录" : StatusNames.Display(cloudStatus!);
        if (cloud?.Completion is not null) display += " · " + cloud.Completion;
        var upload = state is null ? null : new PersonalWrite(work, State: state, Completion: completion);
        return new("state:" + local.Id, PersonalSyncKind.State, work, local.Id, local.Name,
            StatusNames.Display(local.Status), display, conflict, explanation, upload, facts, importedStatus,
            Recommended: recommended);
    }

    internal static ImportedPersonalFacts Import(ImportedPersonalFacts? previous, PersonalSyncRow row)
    {
        var value = row.Import!;
        var facts = previous ?? new(row.WorkId);
        return row.Kind switch
        {
            PersonalSyncKind.Playtime => facts with
            {
                Minutes = Math.Max(value.Minutes ?? 0, facts.Minutes ?? 0),
                FetchedAt = value.FetchedAt
            },
            PersonalSyncKind.Rating => facts with { Rating = value.Rating, FetchedAt = value.FetchedAt },
            PersonalSyncKind.State => facts with
            {
                State = value.State,
                Completion = value.Completion,
                FetchedAt = value.FetchedAt
            },
            _ => throw new OnlineException(OnlineFailure.InvalidRequest)
        };
    }

    // Only the chosen side of a row is populated. Advancing one field must
    // preserve the other field's baseline and the proof of elapsed seconds.
    internal static SyncWorkCheckpoint Checkpoint(LibraryEntry entry, string work, SyncWorkCheckpoint? before,
        PersonalSyncRow? time, PersonalSyncRow? state, DateTimeOffset now)
    {
        var priorTime = time is null ? before : null;
        var priorState = state is null ? before : null;
        var seconds = entry.EffectivePlaySeconds;
        var cloudTime = priorTime?.CloudMinutes ?? time?.Upload?.Minutes ?? time?.Import?.Minutes;
        var carry = before?.CarriedSeconds ?? 0;
        if (time?.Upload is not null)
            carry = before is null ? seconds % 60 : ((IndependentSeconds(entry, before) ?? 0) + carry) % 60;
        else if (time is not null)
            carry = seconds / 60 >= (cloudTime ?? 0) ? seconds % 60 : 0;

        return new(entry.Id, work, priorTime?.LocalSeconds ?? seconds, cloudTime,
            time is null ? before?.AgreedMinutes : Math.Max(cloudTime ?? 0, seconds / 60),
            priorState?.LocalState ?? state?.LocalStateToApply ?? entry.Status,
            priorState?.CloudState ?? state?.Upload?.State ?? state?.Import?.State,
            priorState?.Completion ?? state?.Upload?.Completion ?? state?.Import?.Completion,
            priorTime?.SessionIds ?? [.. entry.Sessions.Select(x => x.Id)], priorTime?.UpdatedAt ??
                now.ToString("o"), carry);
    }
}
