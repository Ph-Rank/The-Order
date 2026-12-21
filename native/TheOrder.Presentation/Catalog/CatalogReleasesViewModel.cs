using TheOrder.Domain;

namespace TheOrder.Presentation;

public sealed class CatalogReleasesViewModel(ICatalogReleaseReader reader, Func<long>? authGeneration = null)
    : ObservableState, IDisposable
{
    public const int MaximumRows = 500;
    private readonly PageRequest request = new();
    private readonly HashSet<string> seenCursors = new(StringComparer.Ordinal);
    private long sourceAuth;

    public string? WorkId { get; private set; }
    public CatalogReleaseEdition[] Items { get; private set; } = [];
    public CatalogReleaseEdition[] VisibleItems { get; private set; } = [];
    public string? KindFilter { get; private set; }
    public string? LanguageFilter { get; private set; }
    public string? PlatformFilter { get; private set; }
    public bool HasFilters => KindFilter is not null || LanguageFilter is not null || PlatformFilter is not null;
    public string[] Kinds { get; private set; } = [];
    public string[] Languages { get; private set; } = [];
    public string[] Platforms { get; private set; } = [];
    public string? NextCursor { get; private set; }
    public DateTimeOffset? FetchedAtUtc { get; private set; }
    public bool Expanded { get; private set; }
    public bool Loaded { get; private set; }
    public bool IsBusy => request.Pending;
    public bool CanLoad => request.Idle && WorkId is not null && Expanded;
    public bool CanNext => CanLoad && NextCursor is not null && Items.Length < MaximumRows;
    public string Message { get; private set; } = "";
    public MetadataState State { get; private set; }
    public long Version => request.Version;
    private long Auth => authGeneration?.Invoke() ?? 0;

    public void SetSource(string? workId)
    {
        workId = CatalogIds.IsNextMoe(workId) ? workId : null;
        if (WorkId == workId && sourceAuth == Auth) return;
        if (!request.Cancel()) return;
        WorkId = workId;
        sourceAuth = Auth;
        Expanded = false;
        Reset();
        State = workId is null ? MetadataState.Idle : MetadataState.Ready;
        NotifyAll();
    }

    // These filters describe only the pages already loaded. They never change remote
    // queries, recognition evidence or local installation identities.
    public void SetFilters(string? kind, string? language, string? platform)
    {
        if (request.Closed) return;
        if (ChangeFilters(kind, language, platform))
        {
            ApplyFilters();
            NotifyAll();
        }
    }

    public void ClearFilters() => SetFilters(null, null, null);

    private bool ChangeFilters(string? kind, string? language, string? platform)
    {
        var previous = (KindFilter, LanguageFilter, PlatformFilter);
        KindFilter = Kinds.Contains(kind) ? kind : null;
        LanguageFilter = Languages.Contains(language) ? language : null;
        PlatformFilter = Platforms.Contains(platform) ? platform : null;
        return previous != (KindFilter, LanguageFilter, PlatformFilter);
    }

    private void ApplyFilters()
    {
        VisibleItems = Items.Where(row => (KindFilter is null || row.Kind == KindFilter)
            && (LanguageFilter is null || row.Languages.Contains(LanguageFilter, StringComparer.Ordinal))
            && (PlatformFilter is null || row.Platforms.Contains(PlatformFilter, StringComparer.Ordinal)))
            .OrderBy(row => CatalogReleaseFacts.KindOrder(row.Kind)).ToArray();
    }

    public Task ExpandAsync()
    {
        if (WorkId is null || !CheckAuth()) return Task.CompletedTask;
        Expanded = true;
        NotifyAll();
        return Loaded ? Task.CompletedTask : LoadAsync();
    }

    public void Collapse()
    {
        if (!Expanded) return;
        Expanded = false;
        Cancel();
    }

    public Task RefreshAsync() => CheckAuth() ? LoadAsync(refresh: true) : Task.CompletedTask;

    public Task NextAsync() => CheckAuth() && CanNext ? LoadAsync(NextCursor) : Task.CompletedTask;

    private bool CheckAuth()
    {
        if (sourceAuth == Auth) return !request.Closed;
        if (!request.Cancel()) return false;
        sourceAuth = Auth;
        Reset();
        State = MetadataState.Ready;
        NotifyAll();
        return !request.Closed;
    }

    private async Task LoadAsync(string? cursor = null, bool refresh = false)
    {
        if (!CanLoad || WorkId is not { } id) return;
        bool append = cursor is not null;
        var auth = Auth;
        await request.RunAsync(async token =>
        {
            State = MetadataState.Loading;
            Message = append ? "读取下一页发行资料…" : "读取发行资料…";
            NotifyAll();
            if (token.IsCancellationRequested || auth != Auth) return;
            var page = await reader.LoadReleasesAsync(id, cursor, refresh, token);
            if (token.IsCancellationRequested || auth != Auth) return;
            if (page.WorkId != id || page.Items.IsDefault || page.Items.Length > 100 ||
                !NextMoeProtocol.StrictCursor(page.NextCursor)
                || page.NextCursor is not null
                    && (page.NextCursor == cursor || append && seenCursors.Contains(page.NextCursor))
                || page.Items.Any(row => !CatalogReleaseFacts.Valid(row, id))
                || page.Items.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != page.Items.Length)
                throw new InvalidDataException();
            Dictionary<string, CatalogReleaseEdition> existing = append
                ? Items.ToDictionary(row => row.Id, StringComparer.Ordinal)
                : [];
            foreach (var row in page.Items)
            {
                if (existing.TryGetValue(row.Id, out var prior) && !prior.SameFacts(row))
                    throw new InvalidDataException();
                existing.TryAdd(row.Id, row);
            }
            if (existing.Count > MaximumRows) throw new InvalidDataException();
            Items = existing.Values.ToArray();
            NextCursor = page.NextCursor;
            FetchedAtUtc = page.FetchedAtUtc;
            Loaded = true;
            Kinds = Items.Select(row => row.Kind).Distinct().OrderBy(CatalogReleaseFacts.KindOrder)
                .ThenBy(value => value, StringComparer.Ordinal).ToArray();
            Languages = Items.SelectMany(row => row.Languages).Distinct().Order(StringComparer.Ordinal).ToArray();
            Platforms = Items.SelectMany(row => row.Platforms).Distinct().Order(StringComparer.Ordinal).ToArray();
            ChangeFilters(KindFilter, LanguageFilter, PlatformFilter);
            ApplyFilters();
            if (!append) seenCursors.Clear();
            if (cursor is not null) seenCursors.Add(cursor);
            if (page.NextCursor is not null) seenCursors.Add(page.NextCursor);
            State = MetadataState.Ready;
            Message = Items.Length == 0 ? "本次未收录发行记录。"
                : NextCursor is null ? $"已载入 {Items.Length} 条发行记录。"
                : Items.Length >= MaximumRows ? $"已载入 {Items.Length} 条，达到本页展示上限；原站仍有后续资料。"
                : $"已载入 {Items.Length} 条，可继续读取下一页。";
        }, error =>
        {
            if (auth != Auth)
            {
                sourceAuth = Auth;
                Reset();
                Cancelled("目录身份已变化，请重新读取。");
            }
            else if (error is OperationCanceledException)
                Cancelled();
            else if (error is not null)
            {
                var transient = error is OnlineException
                {
                    Failure: OnlineFailure.Offline or
                    OnlineFailure.Timeout or OnlineFailure.RateLimited or OnlineFailure.Server
                };
                if (!transient) Reset();
                State = MetadataState.Failed;
                Message = (transient && Items.Length > 0 ? "暂时无法更新，保留之前读取的发行资料。" : "")
                    + (error is OnlineException online ? online.Message : "发行资料未能读取，请重试。");
            }
            NotifyAll();
        });
    }

    private void Cancelled(string message = "读取已取消，可重新读取。")
    {
        State = MetadataState.Cancelled;
        Message = message;
    }

    public void Cancel()
    {
        if (request.Pending && request.Cancel()) Cancelled();
        NotifyAll();
    }

    public void Deactivate()
    {
        if (request.Cancel()) Clear();
    }

    private void Clear()
    {
        WorkId = null;
        Expanded = false;
        Reset();
        State = MetadataState.Idle;
        NotifyAll();
    }

    private void Reset()
    {
        Items = [];
        VisibleItems = [];
        Kinds = Languages = Platforms = [];
        KindFilter = LanguageFilter = PlatformFilter = null;
        NextCursor = null;
        FetchedAtUtc = null;
        Loaded = false;
        Message = "";
        seenCursors.Clear();
    }

    public void Dispose()
    {
        if (request.Cancel(close: true)) Clear();
    }
}
