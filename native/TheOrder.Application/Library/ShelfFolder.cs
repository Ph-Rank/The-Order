namespace TheOrder.Application;

// A folder owns only shelf positions. Personal categories and installation paths stay on the game.
public sealed record ShelfFolder(string Name, ImmutableArray<string> GameIds)
{
    // The shelf root is Guid.Empty. Names are unique only among siblings.
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid ParentId { get; init; }

    public static string NormalizeName(string? input)
    {
        var name = LibraryText.Trim(input ?? "");
        if (name.Length is 0 or > LibraryText.LabelLength || name.Any(char.IsControl))
            throw new InvalidDataException(UiText.Get("请输入有效的文件夹名称。"));
        return name;
    }

    public static void Validate(ImmutableArray<ShelfFolder> folders, ImmutableArray<LibraryEntry> entries)
    {
        if (folders.IsDefault) throw new InvalidDataException(UiText.Get("书架文件夹无效。"));
        if (folders.IsEmpty) return;
        var ids = new HashSet<Guid> { Guid.Empty };
        var available = entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            if (folder is null || folder.GameIds.IsDefault || NormalizeName(folder.Name) != folder.Name
                || !ids.Add(folder.Id) || folder.GameIds.Any(id => !available.Remove(id)))
                throw new InvalidDataException(UiText.Get("书架文件夹重复或包含无效的作品。"));
        }

        // A single walk from the root rejects both dangling parents and disconnected cycles.
        var children = folders.ToLookup(f => f.ParentId);
        foreach (var group in children)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (group.Any(child => !names.Add(child.Name)))
                throw new InvalidDataException(UiText.Get("同一位置已有同名文件夹。"));
        }
        if (Subtree(children, Guid.Empty).Count != ids.Count) throw new InvalidDataException(UiText.Get("书架文件夹层级无效。"));
    }

    public static HashSet<Guid> Subtree(ILookup<Guid, ShelfFolder> children, Guid root)
    {
        var ids = new HashSet<Guid> { root };
        var pending = new Stack<Guid>();
        pending.Push(root);
        while (pending.TryPop(out var parent))
            foreach (var child in children[parent])
                if (ids.Add(child.Id)) pending.Push(child.Id);
        return ids;
    }

    // Deletion leaves empty folders intact. When linking two entries, prefer the surviving
    // game's folder and inherit the other position only if the survivor was on the home shelf.
    internal static ImmutableArray<ShelfFolder> AfterRemoval(ImmutableArray<ShelfFolder> folders,
        ImmutableArray<LibraryEntry> remaining, string? survivor)
    {
        if (folders.IsEmpty) return folders;
        var retained = remaining.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        bool inherit = survivor != null && !folders.Any(f => f.GameIds.Contains(survivor));
        var next = folders.ToBuilder();
        for (int i = 0; i < folders.Length; i++)
        {
            var folder = folders[i];
            var ids = folder.GameIds.RemoveAll(id => !retained.Contains(id));
            if (ids == folder.GameIds) continue;
            if (inherit)
            {
                ids = ids.Add(survivor!);
                inherit = false;
            }
            next[i] = folder with { GameIds = ids };
        }
        return next.MoveToImmutable();
    }

    // AddMissing never moves an existing local game, even when an imported ID is identical.
    internal static ImmutableArray<ShelfFolder> Import(LibrarySnapshot current, ImmutableArray<LibraryEntry> result,
        ImmutableArray<ShelfFolder> incoming)
    {
        if (incoming.IsEmpty) return current.Folders;
        var added = result.Skip(current.Entries.Length).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        // Only import the branches needed for accepted games and explicitly empty folders.
        var source = incoming.ToDictionary(f => f.Id);
        var keep = new HashSet<Guid>();
        foreach (var folder in incoming)
        {
            if (!folder.GameIds.IsEmpty && !folder.GameIds.Any(added.Contains)) continue;
            for (var id = folder.Id; id != Guid.Empty && keep.Add(id); id = source[id].ParentId) { }
        }
        if (keep.Count == 0) return current.Folders;

        var folders = current.Folders.ToBuilder();
        var names = new Dictionary<Guid, Dictionary<string, int>>();
        Dictionary<string, int> Siblings(Guid parent)
        {
            if (!names.TryGetValue(parent, out var group))
                names[parent] = group = new(StringComparer.OrdinalIgnoreCase);
            return group;
        }
        for (int i = 0; i < folders.Count; i++) Siblings(folders[i].ParentId).Add(folders[i].Name, i);
        var children = incoming.ToLookup(f => f.ParentId);
        var pending = new Queue<(Guid Source, Guid Local)>();
        pending.Enqueue((Guid.Empty, Guid.Empty));
        while (pending.TryDequeue(out var parent))
        {
            foreach (var folder in children[parent.Source])
            {
                if (!keep.Contains(folder.Id)) continue;
                var ids = folder.GameIds.Where(added.Contains).ToImmutableArray();
                var siblings = Siblings(parent.Local);
                if (siblings.TryGetValue(folder.Name, out var index))
                    folders[index] = folders[index] with { GameIds = folders[index].GameIds.AddRange(ids) };
                else
                {
                    index = folders.Count;
                    siblings.Add(folder.Name, index);
                    folders.Add(new(folder.Name, ids) { ParentId = parent.Local });
                }
                pending.Enqueue((folder.Id, folders[index].Id));
            }
        }
        return folders.ToImmutable();
    }
}

public abstract record ShelfFolderEdit
{
    public sealed record Create(string Name, ImmutableArray<string> GameIds, Guid ParentId = default) : ShelfFolderEdit;
    public sealed record Rename(Guid Id, string NewName) : ShelfFolderEdit;
    public sealed record Delete(Guid Id) : ShelfFolderEdit;
    public sealed record MoveFolder(Guid Id, Guid ParentId) : ShelfFolderEdit;
    public sealed record Move(ImmutableArray<string> GameIds, Guid Destination) : ShelfFolderEdit;

    internal ImmutableArray<ShelfFolder> Apply(LibrarySnapshot shelf)
    {
        var folders = shelf.Folders;
        switch (this)
        {
            case Delete remove:
                var removed = Find(remove.Id);
                var parent = removed.ParentId;
                var siblings = folders.Where(f => f.ParentId == parent && f.Id != removed.Id)
                    .Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (folders.Any(f => f.ParentId == removed.Id && siblings.Contains(f.Name)))
                    throw new InvalidDataException(UiText.Get("上一级已有同名文件夹，请先重命名子文件夹。"));
                return [.. folders.Where(f => f.Id != removed.Id).Select(f =>
                    f.Id == parent ? f with { GameIds = f.GameIds.AddRange(removed.GameIds) }
                    : f.ParentId == removed.Id ? f with { ParentId = parent } : f)];
            case Rename rename:
                var original = Find(rename.Id);
                var title = Unique(rename.NewName, original.ParentId, original.Id);
                return folders.Replace(original, original with { Name = title });
            case MoveFolder move:
                var moving = Find(move.Id);
                _ = Unique(moving.Name, move.ParentId, moving.Id);
                if (ShelfFolder.Subtree(folders.ToLookup(f => f.ParentId), moving.Id).Contains(move.ParentId))
                    throw new InvalidDataException(UiText.Get("不能将文件夹移入自身或其子文件夹。"));
                return folders.Replace(moving, moving with { ParentId = move.ParentId });
            case Create create:
                var folder = new ShelfFolder(Unique(create.Name, create.ParentId), []) { ParentId = create.ParentId };
                folders = folders.Add(folder);
                return create.GameIds.IsDefaultOrEmpty ? folders : Place(create.GameIds, folder.Id);
            case Move move:
                return Place(move.GameIds, move.Destination);
            default:
                throw new InvalidOperationException();
        }

        ShelfFolder Find(Guid id) => folders.FirstOrDefault(f => f.Id == id)
            ?? throw new StaleLibraryRequestException();

        string Unique(string value, Guid parentId, Guid except = default)
        {
            if (parentId != Guid.Empty) _ = Find(parentId);
            var name = ShelfFolder.NormalizeName(value);
            if (folders.Any(f => f.ParentId == parentId && f.Id != except &&
                f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(UiText.Get("已有同名文件夹，请换一个名称。"));
            return name;
        }

        ImmutableArray<ShelfFolder> Place(ImmutableArray<string> ids, Guid destination)
        {
            if (ids.IsDefaultOrEmpty || !BulkPersonalPatch.SupportsCount(ids.Length))
                throw new InvalidDataException(UiText.Format($"请选择 1 至 {BulkPersonalPatch.MaxEntries} 部作品。"));
            var moving = ids.ToHashSet(StringComparer.Ordinal);
            if (moving.Count != ids.Length || moving.Any(id => shelf.IndexOf(id) < 0))
                throw new StaleLibraryRequestException();
            if (destination != Guid.Empty) _ = Find(destination);
            return [.. folders.Select(folder =>
            {
                var kept = folder.GameIds.RemoveAll(moving.Contains);
                if (folder.Id == destination) kept = kept.AddRange(ids);
                return kept == folder.GameIds ? folder : folder with { GameIds = kept };
            })];
        }
    }
}
