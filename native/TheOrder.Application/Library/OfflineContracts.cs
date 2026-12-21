namespace TheOrder.Application;

public enum ClientOutcome
{
    Success,
    Committed,
    CommittedWithWarning,
    ValidationFailure,
    Conflict,
    Cancelled,
    IoFailure,
    ReadOnly,
    LoadFailure,
    CandidateStale
}

public sealed record ClientResult(ClientOutcome Outcome, string Message)
{
    public bool IsCommitted => Outcome is ClientOutcome.Committed or ClientOutcome.CommittedWithWarning;
    public ImmutableArray<string> ImportedGameIds { get; init; } = [];
    public ImmutableArray<CollectionEdit> CollectionEdits { get; init; } = [];

    internal static ClientResult FromCommit<T>(CommitResult<T> receipt) => receipt.Warning is not null
        ? new(ClientOutcome.CommittedWithWarning,
            UiText.Get("修改已经保存，但存在附加警告：") + receipt.Warning + UiText.Get(" 请勿重复提交。"))
        : new(ClientOutcome.Committed, receipt.CancellationAfterCommit
            ? UiText.Get("修改已经保存。取消发生在提交开始之后。")
            : UiText.Get("修改已经保存。"));

    // Unknown errors must escape the catch filter; they are not failed disk writes.
    internal static ClientResult? WriteFailure(Exception e) => e switch
    {
        LibraryReadOnlyException => new(ClientOutcome.ReadOnly, e.Message),
        CandidateStaleException => new(ClientOutcome.CandidateStale, e.Message),
        NativeProfileException { Code: "LibraryChangedOutsideWriter" } => new(ClientOutcome.Conflict,
            UiText.Get("书架文件已在程序外更改。本次修改未保存，请重新打开 The Order 后核对书架。")),
        StaleLibraryRequestException => new(ClientOutcome.Conflict, UiText.Get("资料已经变化，未保存此次修改。草稿已保留；请核对后取消草稿并重新打开。")),
        OperationCanceledException => new(ClientOutcome.Cancelled, UiText.Get("提交前已取消，修改没有保存。草稿已保留。")),
        InvalidDataException or LibraryWriteLimitException or SessionConflictException =>
            new(ClientOutcome.ValidationFailure, e.Message),
        IOException or UnauthorizedAccessException or DataIsolationException or NativeProfileException =>
            new(ClientOutcome.IoFailure, UiText.Get("文件保存未完成，此次修改未提交。草稿已保留；检查文件占用、磁盘空间或访问权限后可手动重试。")),
        _ => null
    };
}

public sealed record LibraryCapability(bool Loaded, bool CanEdit, string Message);

public sealed record LibraryChoice(string Key, string Label)
{
    public override string ToString() => UiText.Get(Label);

    public static int IndexOf(IReadOnlyList<LibraryChoice> options, string key)
    {
        for (int i = 0; i < options.Count; i++)
            if (options[i].Key == key) return i;
        return -1;
    }
}

public sealed record LibraryQuery(string Text = "", string View = "all", string Status = "all",
    bool Favorites = false, string Category = "", string Tag = "", string MinRating = "", string Sort = "added")
{
    // null searches the library. Guid.Empty opens the root. An ID selects a folder. Never persist it in filters.
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? ShelfPath { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IncludeSubfolders { get; init; }

    // Invalid text matches no items during live editing. Saving a filter additionally
    // requires the parsed number to be within the supported rating scale.
    internal double? MinimumRating()
    {
        if (MinRating.Length == 0) return null;
        bool valid = double.TryParse(MinRating, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var rating) && double.IsFinite(rating);
        return valid ? rating : double.PositiveInfinity;
    }
}

public sealed record GameSummary(string Id, string Name, string Status, double? Rating, bool Favorite,
    string Labels, int InstallationCount, long PlaySeconds)
{
    public ImageAddress? CoverKey { get; init; }
    public bool HasLocalCover { get; init; }
    public string? CatalogWorkId { get; init; }
    public bool AutomaticCover { get; init; }
    public string StatusText => StatusNames.Display(Status);
    // Read-only projection of the stored LibraryEntry.LastPlayedAt; never inferred from other fields.
    public string? LastPlayedAt { get; init; }
    public bool HasPlayHistory { get; init; }
    public string LastPlayedText => LastPlayedNames.Display(LastPlayedAt, HasPlayHistory, DateTimeOffset.Now);

    public override string ToString() => Name;
}

public static class LastPlayedNames
{
    internal static bool TryParse(string? value, out DateTimeOffset time) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out time);

    // 从未游玩: no stored time and no history. 时间未知: history exists but the time is missing or unreadable.
    public static string Display(string? value, bool hasHistory, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value))
            return hasHistory ? UiText.Get("时间未知") : UiText.Get("从未游玩");
        if (!TryParse(value, out var at)) return UiText.Get("时间未知");
        var local = at.ToOffset(now.Offset);
        var days = (now.Date - local.Date).Days;
        return days switch
        {
            < 0 => local.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            0 => UiText.Get("今天 ") + local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            1 => UiText.Get("昨天"),
            < 7 => UiText.Format($"{days} 天前"),
            _ => local.ToString(local.Year == now.Year
                ? UiText.Get("M月d日")
                : "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
        };
    }
}

public static class StatusNames
{
    public static string[] EditOptions() => TheOrder.Domain.GameProgress.Ordered.Select(Display).ToArray();

    public static string Display(string value) => TheOrder.Domain.GameProgress.Valid(value)
        ? UiText.Get(TheOrder.Domain.GameProgress.Label(value))
        : UiText.Get("全部状态");
}

public sealed record LibraryQueryResult(ImmutableArray<GameSummary> Items, int Total,
    ImmutableArray<string> Categories, ImmutableArray<string> Tags)
{
    public ShelfFolder? CurrentFolder { get; init; }
    public bool HasSubfolders { get; init; }
    public ImmutableArray<ShelfFolder> VisibleFolders { get; init; } = [];

    // Computed once on the query thread. Indexing back into the visible projection
    // preserves prepared cover overrides and the current sort order for tied times.
    public int ContinueIndex { get; } = Items.Length == Total ? LatestInstalled(Items) : -1;

    private static int LatestInstalled(ImmutableArray<GameSummary> rows)
    {
        var index = -1;
        DateTimeOffset best = default;
        for (var i = 0; i < rows.Length; i++)
            if (rows[i].InstallationCount > 0 && LastPlayedNames.TryParse(rows[i].LastPlayedAt, out var at)
                && (index < 0 || at > best))
            {
                index = i;
                best = at;
            }
        return index;
    }

    // Matches per play status under every other active condition (the status condition itself
    // ignored), so a status switcher can show what each choice would contain.
    public ImmutableDictionary<string, int> StatusCounts { get; init; } = ImmutableDictionary<string, int>.Empty;
}

public sealed record SavedFilter(string Id, string Name, LibraryQuery Query)
{
    public override string ToString() => Name;
}

public sealed record ClientPreferences(NativeTheme Theme = NativeTheme.System, string Layout = "grid",
    string Sort = "added", ImmutableArray<SavedFilter> SavedFilters = default)
{
    public ImmutableArray<SavedFilter> Filters => SavedFilters.IsDefault ? [] : SavedFilters;
}

public interface IUiPreferencesStore
{
    Task<ClientPreferences> LoadAsync(CancellationToken cancellation);

    Task SaveAsync(ClientPreferences preferences, CancellationToken cancellation);
}

public interface IClientTextRules
{
    string NormalizeSearch(string value);

    ImmutableArray<string> QueryTerms(string value);

    int CompareNames(string a, string b);

    int CompareIds(string a, string b);
}

public interface IOfflineLibraryClient : IAsyncDisposable
{
    LibraryCapability Capability { get; }
    LibrarySnapshot? CurrentSnapshot => null;

    Task<ClientResult> LoadAsync(CancellationToken cancellation);

    Task<LibraryQueryResult> QueryAsync(LibraryQuery query, CancellationToken cancellation);

    Task<GameDetails> DetailsAsync(string id, CancellationToken cancellation);

    Task<ClientResult> SaveAsync(GameDetails details, PersonalInput input, CancellationToken cancellation);

    Task<ClientResult> EditFoldersAsync(LibrarySnapshot expected, ShelfFolderEdit edit, CancellationToken cancellation)
        => Task.FromResult(new ClientResult(ClientOutcome.ReadOnly, UiText.Get("当前书架不支持文件夹。")));

    Task<ClientResult> BatchAsync(ImmutableArray<string> ids, BulkPersonalPatch patch, CancellationToken cancellation);
}
