namespace TheOrder.Domain;

public sealed record CollectionBindings(string? Vndb = null, string? Bangumi = null, string? NextMoe = null)
{
    public static CollectionBindings? Merge(CollectionBindings? left, CollectionBindings? right)
    {
        if (left is null || right is null) return left ?? right;
        return new(MergeId(left.Vndb, right.Vndb), MergeId(left.Bangumi, right.Bangumi),
            MergeId(left.NextMoe, right.NextMoe));
    }

    private static string? MergeId(string? left, string? right)
    {
        if (left is not null && right is not null && left != right)
            throw new InvalidDataException("两条书架记录的手动同步编号不同，无法合并。");
        return left ?? right;
    }

    internal void Validate()
    {
        if (Vndb == null && Bangumi == null && NextMoe == null ||
            Vndb is { } vn && !CatalogIds.IsVndbBinding(vn) ||
            Bangumi is { } bgm && !CatalogIds.IsNumber(bgm) ||
            NextMoe is { } nm && !CatalogIds.IsCanonicalNextMoe(nm))
            throw new InvalidDataException("手动同步编号无效。");
    }
}
