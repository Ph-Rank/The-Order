namespace TheOrder.Application;

public sealed record LibrarySnapshot(ImmutableArray<LibraryEntry> Entries, LibraryRecovery Recovery,
    LibraryAccess Access = LibraryAccess.ValidWritable, string? ReadOnlyReason = null)
{
    // Entry generations travel with the exact rows that were reviewed. Synthetic
    // snapshots have no write authority. Neither kind retains live requests.
    internal sealed record Origin(
        EntryVersion Version, long EvidenceRevision, long LaunchIncarnation, long OptionsRevision = 0);

    public ImmutableArray<ShelfFolder> Folders { get; init; } = [];
    internal ImmutableArray<Origin> Origins { get; init; }
    private readonly Dictionary<string, int> ordinals = Index(Entries);

    public ImmutableArray<LibraryEntry> Entries
    {
        get;
        init
        {
            if (value == field) return;
            if (field.Length != value.Length || !SameOrder(field, value)) ordinals = Index(value);
            field = value;
            Origins = default;
            nextMoeOwners = null;
        }
    } = Entries;

    public bool Equals(LibrarySnapshot? other) => other is not null && Entries == other.Entries
        && Folders == other.Folders && Recovery == other.Recovery
        && Access == other.Access && ReadOnlyReason == other.ReadOnlyReason;

    public override int GetHashCode() => HashCode.Combine(Entries, Folders, Recovery, Access, ReadOnlyReason);

    private static bool SameOrder(ImmutableArray<LibraryEntry> old, ImmutableArray<LibraryEntry> next)
    {
        for (int i = 0; i < next.Length; i++)
            if (old[i].Id != next[i].Id) return false;
        return true;
    }

    // Only personal sync needs this index. It belongs to the same rows as ordinals.
    private volatile ILookup<string?, LibraryEntry>? nextMoeOwners;

    internal ILookup<string?, LibraryEntry> NextMoeOwners =>
        nextMoeOwners ??= Entries.ToLookup(CollectionIdentity.NextMoe, StringComparer.Ordinal);

    internal EntryVersion? VersionOf(string id)
    {
        int index = IndexOf(id);
        return index < 0 ? null : Origins.IsDefault ? default(EntryVersion) : Origins[index].Version;
    }

    internal GameDetails Details(string id)
    {
        int i = IndexOf(id);
        if (i < 0) throw new InvalidDataException(UiText.Get("游戏不存在。"));
        return new(Entries[i], Origins.IsDefault ? default : Origins[i].Version);
    }

    internal static Dictionary<string, int> Index(ImmutableArray<LibraryEntry> entries)
    {
        var index = new Dictionary<string, int>(entries.Length, StringComparer.Ordinal);
        for (int i = 0; i < entries.Length; i++) index.Add(entries[i].Id, i);
        return index;
    }

    internal int IndexOf(string? id) => id is null ? -1 : ordinals.GetValueOrDefault(id, -1);

    // Most edits keep every row at its old position. The position is never authority.
    internal int IndexOf(string id, int hint) =>
        (uint)hint < (uint)Entries.Length && Entries[hint].Id == id ? hint : IndexOf(id);

    public LibraryEntry? Find(string? id)
    {
        int i = IndexOf(id);
        return i >= 0 ? Entries[i] : null;
    }
}

// A details projection is also its edit baseline. The version guards deletion,
// replacement and recovery. Each editor then compares only the fields it owns.
public readonly record struct EntryVersion(Guid Epoch, Guid Generation);
