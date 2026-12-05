using TheOrder.Application;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using TheOrder.Domain;

namespace TheOrder.Application;

public sealed partial class OfflineLibraryClient(ITransactionalLibraryFactory factory, IClientTextRules text) : IOfflineLibraryClient, IRecognitionLibrarySource
{
    private readonly SemaphoreSlim lifetime = new(1, 1);
    private TransactionalLibrary? library;
    private LibraryCapability capability = new(false, false, UiText.Get("尚未读取书架"));
    private readonly object indexLock = new();
    private LibrarySnapshot? indexedSnapshot;
    private QueryIndex? index;
    private bool disposed;
    public LibraryCapability Capability => Volatile.Read(ref capability);
    public async Task<ClientResult> LoadAsync(CancellationToken cancellation)
    {
        await lifetime.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // UI refresh cannot replace the writer underneath the application-owned engine.
            if (library?.HasSessionEngine == true) return new(ClientOutcome.Success, UiText.Get("已从当前会话书架刷新。"));
            if (library is not null) { await library.ShutdownAsync().ConfigureAwait(false); library = null; }
            Volatile.Write(ref capability, new(false, false, UiText.Get("正在加载…")));
            library = await factory.OpenAsync(cancellation).ConfigureAwait(false);
            var snapshot = library.Snapshot;
            Volatile.Write(ref capability, new(true, snapshot.Access == LibraryAccess.ValidWritable,
                snapshot.ReadOnlyReason is not null ? UiText.Get("资料可以查看，但当前容量条件下无法安全保存。已禁用编辑，原文件保持不变。") : (snapshot.Recovery == LibraryRecovery.Backup ? UiText.Get("已从有效备份加载书架，请核对最近的记录。") : UiText.Get("书架已加载，修改会保存在当前资料目录。"))));
            return new(ClientOutcome.Success, snapshot.Recovery == LibraryRecovery.Backup ? Capability.Message : "");
        }
        catch (OperationCanceledException) { return new(ClientOutcome.Cancelled, UiText.Get("读取已取消。")); }
        catch (Exception e) when (e is IOException or InvalidDataException or DataIsolationException or UnauthorizedAccessException or NativeProfileException)
        {
            Volatile.Write(ref capability, new(false, false, UiText.Get("书架未能读取，原文件已保留。请检查隔离目录与资料完整性。")));
            return new(ClientOutcome.LoadFailure, Capability.Message);
        }
        finally { lifetime.Release(); }
    }
    internal TransactionalLibrary Required() => library ?? throw new InvalidOperationException(UiText.Get("书架尚未加载。"));
    public LibrarySnapshot? CurrentSnapshot => library?.Snapshot;
    public Task<byte[]> ExportBackupAsync(CancellationToken cancellation) => Required().ExportPortableAsync(cancellation);
    public Task<LibraryRestorePreview> PreviewRestoreAsync(ReadOnlyMemory<byte> document, LibraryRestoreMode mode, CancellationToken cancellation)
        => Required().PreviewRestoreAsync(document, mode, cancellation);
    public async Task<ClientResult> RestoreBackupAsync(LibraryRestorePreview preview,
        Func<ReadOnlyMemory<byte>, int, CancellationToken, Task> rollback, CancellationToken cancellation)
    {
        try { return Present(await Required().RestoreAsync(preview, rollback, cancellation).ConfigureAwait(false)); }
        catch (SessionConflictException e) { return new(ClientOutcome.ValidationFailure, e.Message); }
        catch (Exception e) when (Expected(e)) { return Failure(e); }
    }
    public SessionEngine CreateSessionEngine(IFilesystemIdentity filesystem, IGameProcessPlatform platform, ILaunchPositionStore positions,
        ISessionClock clock, ISessionRecoveryTokens tokens, ISessionPowerEvents? power = null, LaunchPolicy? launchPolicy = null,
        bool requireRecordingMinimum = false)
        => new(Required(), filesystem, platform, positions, clock, tokens, power, launchPolicy: launchPolicy, requireRecordingMinimum: requireRecordingMinimum);
    public Task<RecognitionEntrySnapshot> CaptureRecognitionAsync(string id, CancellationToken cancellation) => Required().CaptureRecognitionAsync(id, cancellation);
    public Task<bool> IsRecognitionCurrentAsync(RecognitionEntrySnapshot snapshot, CancellationToken cancellation) => Required().IsRecognitionCurrentAsync(snapshot, cancellation);
    public Task<ImmutableArray<string>> RecognitionTargetsAsync(ImmutableArray<string> selected, RecognitionMode mode, CancellationToken cancellation)
    {
        var snapshot = Required().Snapshot;
        return Task.Run(() => { cancellation.ThrowIfCancellationRequested(); var requested = selected.IsDefaultOrEmpty ? null : selected.ToHashSet(StringComparer.Ordinal);
            var ids = snapshot.Entries.Where(e => (requested is null || requested.Contains(e.Id)) && !e.Installations.IsEmpty && (mode == RecognitionMode.Reidentify || e.Metadata is null || string.IsNullOrWhiteSpace(e.Metadata.CoverUrl))).Select(e => e.Id).Take(RecognitionQueue.MaximumJobs + 1).ToImmutableArray();
            if (ids.Length > RecognitionQueue.MaximumJobs) throw new InvalidDataException(UiText.Get("一次最多识别 1,000 个条目，请缩小选择范围。")); return ids;
        }, cancellation);
    }
    public Task<LibraryQueryResult> QueryAsync(LibraryQuery query, CancellationToken cancellation)
    {
        var snapshot = Required().Snapshot;
        return Task.Run(() =>
        {
            QueryIndex current;
            lock (indexLock)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!ReferenceEquals(indexedSnapshot, snapshot)) { index = new(snapshot.Entries, text, cancellation); indexedSnapshot = snapshot; }
                current = index!;
            }
            return current.Query(query, cancellation);
        }, cancellation);
    }
    public Task<GameDetails> DetailsAsync(string id, CancellationToken cancellation) => Required().DetailsAsync(id, cancellation);
    public async Task<ClientResult> SaveAsync(GameDetails details, PersonalInput input, CancellationToken cancellation)
    {
        try
        {
            // Parsing/normalization is part of the Application operation, never a View responsibility.
            var patch = await Task.Run(() =>
            {
                var old = details.Personal;
                var aspects = PersonalValues.ParseAspectChange(input.AspectScores);
                var rating = aspects.IsSpecified ? old.Rating : PersonalValues.ParseRating(input.Rating);
                return new PersonalPatch
                {
                    Name = new(input.Name != old.Name, input.Name), Status = new(input.Status != old.Status, input.Status),
                    Rating = new(rating != old.Rating, rating), AspectScores = aspects,
                    Favorite = new(input.Favorite != old.Favorite, input.Favorite), Notes = new(input.Notes != old.Notes, input.Notes),
                    Categories = new(input.Categories != string.Join(", ", old.Categories), text.SplitLabels(input.Categories)),
                    Tags = new(input.Tags != string.Join(", ", old.Tags), text.SplitLabels(input.Tags))
                };
            }, cancellation).ConfigureAwait(false);
            var receipt = await Required().SavePersonalAsync(details.Token, patch, cancellation).ConfigureAwait(false);
            var edit = CollectionEdit.From(receipt.Value, details.Token.Original.Status, details.Token.Original.Rating, details.Token.Original.AspectScores);
            return Present(receipt) with { CollectionEdits = edit.Fields == CollectionFields.None ? [] : [edit] };
        }
        catch (Exception e) when (Expected(e)) { return Failure(e); }
    }
    public async Task<ClientResult> BatchAsync(ImmutableArray<string> ids, BulkPersonalPatch patch, CancellationToken cancellation)
    {
        try
        {
            var receipt = await Required().UpdateBatchAsync(ids, patch, cancellation).ConfigureAwait(false);
            return Present(receipt) with { CollectionEdits = receipt.Value };
        }
        catch (Exception e) when (Expected(e)) { return Failure(e); }
    }
    internal static ClientResult Present<T>(CommitResult<T> receipt) => receipt.Warning is not null
        ? new(ClientOutcome.CommittedWithWarning, UiText.Get("修改已经保存，但存在附加警告：") + receipt.Warning + UiText.Get(" 请勿重复提交。"))
        : new(ClientOutcome.Committed, receipt.CancellationAfterCommit ? UiText.Get("修改已经保存。取消发生在提交开始之后。") : UiText.Get("修改已经保存。"));
    public async Task<ClientResult> RemoveEntriesAsync(ImmutableArray<string> ids, CancellationToken cancellation)
    {
        try { return Present(await Required().DeleteBatchAsync(ids, cancellation).ConfigureAwait(false)); }
        catch (Exception e) when (Expected(e)) { return Failure(e); }
    }
    internal static bool Expected(Exception e) => e is InvalidDataException or LibraryWriteLimitException or LibraryReadOnlyException or StaleLibraryRequestException or CandidateStaleException or OperationCanceledException or IOException or UnauthorizedAccessException or DataIsolationException or NativeProfileException;
    internal static ClientResult Failure(Exception e) => e switch
    {
        LibraryReadOnlyException => new(ClientOutcome.ReadOnly, e.Message),
        CandidateStaleException => new(ClientOutcome.CandidateStale, e.Message),
        NativeProfileException { Code: "LibraryChangedOutsideWriter" } => new(ClientOutcome.Conflict,
            UiText.Get("书架文件已在程序外更改。本次修改未保存，请重新打开 The Order 后核对书架。")),
        StaleLibraryRequestException => new(ClientOutcome.Conflict, UiText.Get("资料已经变化，未保存此次修改。草稿已保留；请核对后取消草稿并重新打开。")),
        OperationCanceledException => new(ClientOutcome.Cancelled, UiText.Get("提交前已取消，修改没有保存。草稿已保留。")),
        InvalidDataException or LibraryWriteLimitException => new(ClientOutcome.ValidationFailure, e.Message),
        _ => new(ClientOutcome.IoFailure, UiText.Get("文件保存未完成，此次修改未提交。草稿已保留；检查文件占用、磁盘空间或访问权限后可手动重试。"))
    };
    public async ValueTask DisposeAsync()
    {
        await lifetime.WaitAsync().ConfigureAwait(false);
        try { if (disposed) return; disposed = true; if (library is not null) await library.ShutdownAsync().ConfigureAwait(false); }
        finally { lifetime.Release(); }
    }

    private sealed class QueryIndex
    {
        private sealed record Item(GameSummary Summary, string SearchText, string[]? SeparateFields, ImmutableArray<string> Categories, ImmutableArray<string> Tags,
            bool Unmatched, bool Unconfigured, string Added, string Recent);
        private readonly ImmutableArray<Item> items;
        // A snapshot has five sort orders. Populate only after a query actually sorted the entire
        // shelf. Sparse first searches pay only for their matches, and published lists are read-only.
        private readonly List<Item>?[] orders = new List<Item>?[5];
        private readonly ImmutableArray<string> categories, tags;
        private readonly IClientTextRules text;
        public QueryIndex(ImmutableArray<LibraryEntry> entries, IClientTextRules text, CancellationToken cancellation)
        {
            this.text = text;
            var built = ImmutableArray.CreateBuilder<Item>(entries.Length);
            var allCategories = new HashSet<string>(StringComparer.Ordinal); var allTags = new HashSet<string>(StringComparer.Ordinal);
            // A catalog title often repeats the display name immediately before it.
            string? previousField = null;
            string previousNormalized = "";
            Func<string, string> normalizeField = field =>
            {
                if (field == previousField) return previousNormalized;
                previousField = field;
                previousNormalized = text.NormalizeSearch(field);
                return previousNormalized;
            };
            foreach (var e in entries)
            {
                cancellation.ThrowIfCancellationRequested();
                var combinedTags = e.CustomTags.AddRange(e.Metadata?.Tags ?? []);
                var fields = new[] { e.Name, e.Metadata?.Title ?? "", e.Metadata?.OriginalTitle ?? "" }.Concat(e.Metadata?.Aliases ?? []).Concat(e.Metadata?.Developers ?? [])
                    .Concat(e.Categories).Concat(combinedTags).Concat(e.Installations.Select(i => i.Folder));
                var normalized = fields.Select(normalizeField).ToArray();
                // The production normalizer retains letters and numbers. Other text rules may
                // produce NUL, in which case their field boundaries must remain explicit.
                bool separate = Array.Exists(normalized, static value => value.Contains('\0'));
                var preferred = e.Installations.FirstOrDefault(i => i.Id == e.PreferredInstallationId) ?? (e.Installations.Length == 1 ? e.Installations[0] : null);
                var seconds = e.EffectivePlaySeconds;
                built.Add(new(new GameSummary(e.Id, e.Name, e.Status, e.PersonalRating, e.Favorite, string.Join(" · ", e.Categories.Concat(e.CustomTags).Take(4)), e.Installations.Length, seconds) { CoverKey = ImageSourceKeys.For(e), HasLocalCover = e.LocalCover is not null, CatalogWorkId = e.Metadata?.Id, AutomaticCover = e.LocalCover is null && (e.CoverChoice is null || e.CoverChoice.WorkId != e.Metadata?.Id), LastPlayedAt = e.LastPlayedAt, HasPlayHistory = seconds > 0 || e.PlayCount > 0 || e.Sessions.Any(s => s.Native?.AwaitingRecordingMinimum != true) },
                    separate ? "" : string.Join('\0', normalized), separate ? normalized : null, e.Categories, combinedTags,
                    e.Installations.Length > 0 && string.IsNullOrEmpty(e.Metadata?.CoverUrl),
                    e.Installations.Length > 0 && (preferred?.Executable is null || !LaunchFileDiscovery.IsLaunchFile(preferred.Executable)), e.AddedAt, e.LastPlayedAt ?? ""));
                allCategories.UnionWith(e.Categories); allTags.UnionWith(combinedTags);
            }
            items = built.MoveToImmutable();
            var comparer = Comparer<string>.Create(text.CompareNames);
            categories = [.. allCategories.Order(comparer)]; tags = [.. allTags.Order(comparer)];
        }
        public LibraryQueryResult Query(LibraryQuery query, CancellationToken cancellation)
        {
            var terms = text.QueryTerms(query.Text);
            bool containsSeparator = terms.Any(static term => term.Contains('\0'));
            double? minimum = query.MinRating.Length == 0 ? null : double.TryParse(query.MinRating, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) ? parsed : double.PositiveInfinity;
            int slot = query.Sort switch { "name" => 1, "rating" => 2, "playtime" => 3, "recent" => 4, _ => 0 };
            var cached = Volatile.Read(ref orders[slot]);
            bool tiedRows = false;
            bool searchInOriginalOrder = !terms.IsEmpty;
            ReadOnlySpan<Item> candidates = cached is null || searchInOriginalOrder ? items.AsSpan() : CollectionsMarshal.AsSpan(cached);
            var result = new List<Item>();
            foreach (var item in candidates)
            {
                cancellation.ThrowIfCancellationRequested(); var s = item.Summary;
                if (query.View switch { "local" => s.InstallationCount == 0, "wishlist" => s.InstallationCount != 0, "unmatched" => !item.Unmatched, "unconfigured" => !item.Unconfigured, _ => false }) continue;
                if (query.Status != "all" && query.Status != s.Status || query.Favorites && !s.Favorite || query.Category.Length > 0 && !item.Categories.Contains(query.Category)
                    || query.Tag.Length > 0 && !item.Tags.Contains(query.Tag) || minimum.HasValue && (!s.Rating.HasValue || s.Rating.Value < minimum.Value)) continue;
                if (Matches(item, terms, containsSeparator)) result.Add(item);
            }
            if (cached is null)
            {
                result.Sort(Compare);
                if (result.Count == items.Length && !tiedRows) Volatile.Write(ref orders[slot], result);
            }
            else if (searchInOriginalOrder)
            {
                if (result.Count == items.Length) result = cached;
                else result.Sort(Compare);
            }
            cancellation.ThrowIfCancellationRequested();
            return new([.. result.Select(i => i.Summary)], items.Length, categories, tags);

            int Compare(Item a, Item b)
            {
                int order = query.Sort switch
                {
                    "name" => 0, "rating" => (b.Summary.Rating ?? -1).CompareTo(a.Summary.Rating ?? -1),
                    "playtime" => b.Summary.PlaySeconds.CompareTo(a.Summary.PlaySeconds), "recent" => string.CompareOrdinal(b.Recent, a.Recent), _ => string.CompareOrdinal(b.Added, a.Added)
                };
                if (order == 0) order = text.CompareNames(a.Summary.Name, b.Summary.Name);
                if (order != 0) return order;
                int ids = text.CompareIds(a.Summary.Id, b.Summary.Id);
                // Distinct rows comparing equal make a filtered full order unsafe: List.Sort
                // is unstable. Comparisons of the pivot with itself do not indicate a tie.
                if (ids == 0 && !ReferenceEquals(a, b)) tiedRows = true;
                return ids;
            }
        }
        private static bool Matches(Item item, ImmutableArray<string> terms, bool containsSeparator)
        {
            if (item.SeparateFields is { } fields)
            {
                foreach (var term in terms)
                    if (!Array.Exists(fields, field => field.Contains(term, StringComparison.Ordinal))) return false;
                return true;
            }
            if (containsSeparator) return false;
            foreach (var term in terms)
                if (!item.SearchText.Contains(term, StringComparison.Ordinal)) return false;
            return true;
        }
    }
}
