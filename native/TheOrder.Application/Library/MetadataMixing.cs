namespace TheOrder.Application;

public static class MetadataMixing
{
    // A direct-only mix has no catalog base. Never substitute a composed description
    // or a manual collection binding when choosing metadata to read.
    internal static WorkMetadata? BaseWork(LibraryEntry entry) =>
        entry.MetadataMix is { } mix ? mix.Base : entry.Metadata;

    public static string? NextMoeId(LibraryEntry entry) =>
        BaseWork(entry) is { } work && entry.Metadata?.Id == work.Id && CatalogIds.IsNextMoe(work.Id)
            ? work.Id
            : null;

    public static WorkMetadata? Compose(MetadataMix mix)
    {
        var result = mix.Base;
        foreach (var layer in mix.Layers)
        {
            var w = layer.Work;
            result ??= w with
            {
                Description = "",
                ReleaseDate = null,
                ReleaseDatePrecision = null,
                Developers = [],
                Tags = [],
                Ratings = [],
                Characters = [],
                CoverUrl = null,
                Covers = [],
                BannerUrl = null
            };
            foreach (var field in layer.Fields)
                result = field switch
                {
                    "description" when !layer.FillOnly || string.IsNullOrWhiteSpace(result.Description) => result with
                    {
                        Description = w.Description
                    },
                    "releaseDate" when !layer.FillOnly || string.IsNullOrWhiteSpace(result.ReleaseDate) => result with
                    {
                        ReleaseDate = w.ReleaseDate,
                        ReleaseDatePrecision = w.ReleaseDatePrecision
                    },
                    "developers" when !layer.FillOnly || result.Developers.IsEmpty => result with
                    {
                        Developers = w.Developers
                    },
                    "tags" when !layer.FillOnly || result.Tags.IsEmpty => result with { Tags = w.Tags },
                    "ratings" => result with
                    {
                        Ratings = layer.FillOnly ? [.. result.Ratings
                            .Concat(w.Ratings.Where(r => !result.Ratings.Any(s => s.Source == r.Source)))]
                        : [.. result.Ratings.Where(r => !w.Ratings.Any(s => s.Source == r.Source)).Concat(w.Ratings)]
                    },
                    "characters" when !layer.FillOnly || result.Characters.IsEmpty => result with
                    {
                        Characters = w.Characters
                    },
                    "cover" when !layer.FillOnly || string.IsNullOrWhiteSpace(result.CoverUrl) => result with
                    {
                        CoverUrl = w.CoverUrl,
                        Covers = w.Covers
                    },
                    _ => result
                };
            result = result with
            {
                References = [.. result.References.Concat(w.References).DistinctBy(r => (r.Source, r.Id))]
            };
        }
        return result;
    }

    internal static MetadataMix? Merge(WorkMetadata work, MetadataMix? left, MetadataMix? right)
    {
        if (left is null && right is null) return null;
        ValidateMergeIdentity(work, left);
        ValidateMergeIdentity(work, right);
        var layers = (left?.Layers ?? []).ToBuilder();
        foreach (var layer in right?.Layers ?? [])
        {
            var existing = layers.FirstOrDefault(x => x.Source == layer.Source);
            if (existing is null)
                layers.Add(layer);
            else if (existing.SourceId != layer.SourceId)
                throw new InvalidDataException("直接资料源编号冲突，请先核对资料源再合并。");
            else if (!existing.SameContent(layer))
                throw new InvalidDataException("直接资料源的字段或内容不同，请先统一资料源设置再合并。");
        }
        return new(work, layers.ToImmutable());
    }

    private static void ValidateMergeIdentity(WorkMetadata work, MetadataMix? mix)
    {
        foreach (var layer in mix?.Layers ?? [])
        {
            // A layer can cross catalog IDs only when the new work explicitly identifies
            // that same source record. Release references do not identify a separate VNDB work.
            if (!CollectionIdentity.TryReadSourceWorkId(work, layer.Source, out var reference)
                || reference is not null && reference != layer.SourceId
                || mix!.Base?.Id != work.Id && layer.Work.Id != work.Id && reference is null)
                throw new InvalidDataException("补充资料与要关联的作品不一致或无法确认。请先在作品的「补充资料」中撤回相关来源，再重新关联；原书架条目已保留。");
        }
    }
}
