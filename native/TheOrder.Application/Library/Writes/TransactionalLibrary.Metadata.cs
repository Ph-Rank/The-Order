namespace TheOrder.Application;

public sealed partial class TransactionalLibrary
{
    public Task<CommitResult<LibraryEntry>> AddAsync(WorkMetadata work, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return Mutate(games =>
        {
            work = codec.NormalizeWork(work);
            var existing = games.FirstOrDefault(e => e.Metadata?.Id == work.Id);
            if (existing is not null) return (games, existing);
            var entry = new LibraryEntry(newId(), work.Title, now()) { Metadata = work };
            return (games.Add(entry), entry);
        }, cancellation);
    }

    public Task<CommitResult<LibraryEntry>> LinkAsync(string id, WorkMetadata work, bool preserveName = false,
        bool preserveMergedName = false, CancellationToken cancellation = default)
        => LinkCoreAsync(id, work, preserveName, preserveMergedName, null, cancellation);

    public async Task<CommitResult<LibraryEntry>> CommitLinkAsync(string id, WorkMetadata work,
        RequestToken token, bool preserveName = false, bool preserveMergedName = false,
        CancellationToken cancellation = default, Func<Task>? verifyBeforeCommit = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        try
        {
            return await LinkCoreAsync(id, work, preserveName, preserveMergedName, token, cancellation,
                verifyBeforeCommit).ConfigureAwait(false);
        }
        finally
        {
            await FinishRequestAsync(token).ConfigureAwait(false);
        }
    }

    private Task<CommitResult<LibraryEntry>> LinkCoreAsync(string id, WorkMetadata work, bool preserveName,
        bool preserveMergedName, RequestToken? token, CancellationToken cancellation,
        Func<Task>? verifyBeforeCommit = null)
    {
        return Mutate(games =>
        {
            if (token is not null) AssertToken(id, token);
            work = codec.NormalizeWork(work);
            var source = Find(id);
            var target = games.FirstOrDefault(entry => entry.Id != id && entry.Metadata?.Id == work.Id);
            if (target is not null)
            {
                // A second entry may have been refreshed since the user initiated this link.
                var slot = RequestFor(target.Id);
                if (slot.Pending is not null || token is not null && slot.Revision > token.Revision)
                    throw new StaleLibraryRequestException();
            }

            string? customName = null;
            if (preserveName || codec.ProtectsName(source))
                customName = source.Name;
            else if (preserveMergedName && target?.Metadata is not null && codec.ProtectsName(target))
                customName = target.Name;

            var linked = EntryLink.Apply(source, target, work, customName);
            if (target is not null) games = games.Remove(target);
            return (games.Replace(source, linked), linked);
        }, cancellation, id, verifyBeforeCommit: verifyBeforeCommit);
    }

    internal Task<CommitResult<LibraryEntry>> CommitCatalogRedirectAsync(string id, string originalId,
        WorkMetadata canonical,
        RequestToken token, CancellationToken cancellation) => Mutate(games =>
    {
        AssertToken(id, token);
        var entry = Find(id);
        if (MetadataMixing.NextMoeId(entry) != originalId)
            throw new StaleLibraryRequestException();

        var changed = ReplaceCatalogAssociation(games, entry, canonical);
        changed.ValidateExtensions();
        return (games.SetItem(EntryIndex(entry.Id), changed), changed);
    }, cancellation, id);

    internal Task<CommitResult<LibraryEntry>> RepairCatalogAssociationAsync(GameDetails details, string oldId,
        WorkMetadata canonical, bool confirmed, CancellationToken cancellation) => MutateExtras(details, entry =>
    {
        var games = current.Entries;
        if (canonical.Id == oldId || !CatalogIds.IsNextMoe(canonical.Id))
            throw new InvalidDataException("无法确认 NextMoe 的合并目标。");
        if (games.Any(other => other.Id != entry.Id && (other.Metadata?.Id == canonical.Id
            || CollectionIdentity.NextMoe(other) is { } workId
                && (workId == canonical.Id || !confirmed && workId == oldId))))
            throw new InvalidDataException($"书架里有其他作品使用 #{oldId} 或 #{canonical.Id}，请选择对应条目。");

        if (MetadataMixing.NextMoeId(entry) == oldId)
        {
            if (!confirmed && entry.CollectionBindings?.NextMoe is { } bound && bound != oldId && bound != canonical.Id)
                throw new InvalidDataException($"已手动绑定到 #{bound}，请确认要使用的 NextMoe 关联。");
            return ReplaceCatalogAssociation(games, entry, canonical, replaceSyncBinding: confirmed);
        }
        if (entry.CollectionBindings?.NextMoe != oldId) throw new StaleLibraryRequestException();
        return entry with { CollectionBindings = entry.CollectionBindings with { NextMoe = canonical.Id } };
    }, cancellation);

    private LibraryEntry ReplaceCatalogAssociation(ImmutableArray<LibraryEntry> games, LibraryEntry entry,
        WorkMetadata canonical,
        bool replaceSyncBinding = false)
    {
        var originalId = entry.Metadata?.Id;
        var work = codec.NormalizeWork(canonical);
        if (!CatalogIds.IsNextMoe(work.Id))
            throw new InvalidDataException("NextMoe 返回的作品编号无效。");
        if (games.Any(other => other.Id != entry.Id && (other.Metadata?.Id == work.Id
            || CollectionIdentity.NextMoe(other) == work.Id)))
            throw new InvalidDataException($"书架上已有作品关联到 #{work.Id}，请选择对应条目。");

        var mix = entry.MetadataMix;
        if (mix is not null)
        {
            foreach (var layer in mix.Layers)
                if (!CollectionIdentity.TryReadSourceWorkId(work, layer.Source, out var reference)
                    || reference is not null && reference != layer.SourceId)
                    throw new InvalidDataException("新目录编号与已确认的补充资料冲突，请先核对资料源。");
            mix = mix with { Base = work };
        }

        var bindings = entry.CollectionBindings;
        if (bindings?.NextMoe is { } bound && (bound == originalId || replaceSyncBinding))
            bindings = bindings with { NextMoe = work.Id };
        return entry with
        {
            CollectionBindings = bindings,
            MetadataMix = mix,
            Metadata = mix is null ? work : MetadataMixing.Compose(mix),
            NameIsCustom = true,
            CoverChoice = entry.CoverChoice is { } cover && cover.WorkId == originalId
                ? cover with { WorkId = work.Id }
                : null
        };

    }

    public Task<CommitResult<bool>> DeleteWishlistAsync(string id, CancellationToken cancellation) => Mutate(games =>
    {
        var entry = Find(id);
        if (!entry.Installations.IsEmpty)
            throw new InvalidDataException(UiText.Get("此条目已有本地安装，不能作为愿望条目移除。"));
        return (games.RemoveAt(EntryIndex(entry.Id)), true);
    }, cancellation);

    internal Task<CommitResult<LibraryEntry>> BindCollectionAsync(CollectionBindingPreview preview,
        CancellationToken cancellation, bool catalogAssociation)
        => MutateExtras(preview.Details, entry =>
        {
            var games = current.Entries;
            if (catalogAssociation && preview.Site == CollectionSite.NextMoe)
                return ReplaceCatalogAssociation(games, entry, preview.Work, replaceSyncBinding: true);
            if (games.Any(other => other.Id != entry.Id &&
                CollectionIdentity.Resolve(other, preview.Site) == preview.WorkId))
                throw new InvalidDataException($"编号 {preview.WorkId} 已用于同步书架中的另一部作品。");

            var changed = preview.WithBinding(entry);
            return changed.CollectionBindings == entry.CollectionBindings ? entry : changed;
        }, cancellation);

    public Task<CommitResult<LibraryEntry>> ApplySourceAsync(GameDetails details, MetadataSourceLayer layer,
        CancellationToken cancellation = default) => MutateExtras(details, e =>
    {
        layer = layer with { Work = codec.NormalizeWork(layer.Work) };
        if (!CollectionIdentity.TryReadSourceWorkId(e.Metadata, layer.Source, out var reference)
            || reference is not null && reference != layer.SourceId)
            throw new InvalidDataException("资料源编号与当前作品不同，请先核对作品和版本。");
        var mix = e.MetadataMix ?? new(e.Metadata, []);
        mix = mix with { Layers = mix.Layers.RemoveAll(x => x.Source == layer.Source).Add(layer) };
        return e with { MetadataMix = mix, Metadata = MetadataMixing.Compose(mix) };
    }, cancellation);

    public Task<CommitResult<LibraryEntry>> RemoveSourceAsync(GameDetails details, string source,
        CancellationToken cancellation = default) => MutateExtras(details, e =>
    {
        var mix = e.MetadataMix ?? throw new InvalidDataException("没有可撤回的直接资料。");
        mix = mix with { Layers = mix.Layers.RemoveAll(x => x.Source == source) };
        var metadata = MetadataMixing.Compose(mix);
        return e with
        {
            Metadata = metadata,
            MetadataMix = mix.Layers.IsEmpty ? null : mix,
            CoverChoice = e.CoverChoice?.WorkId == metadata?.Id ? e.CoverChoice : null
        };
    }, cancellation);
}
