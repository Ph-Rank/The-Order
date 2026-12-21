using System.Collections.Immutable;

namespace TheOrder.Domain;

public sealed record MetadataSourceLayer(string Source, string SourceId, WorkMetadata Work,
    ImmutableArray<string> Fields, bool FillOnly)
{
    public bool SameContent(MetadataSourceLayer other) =>
        this with { Fields = other.Fields, Work = other.Work } == other
        && (Fields == other.Fields || Fields.SequenceEqual(other.Fields))
        && WorkMetadata.SameLibraryFacts(Work, other.Work);

    internal void Validate()
    {
        bool validId = SourceId != null && Source switch
        {
            "vndb" => CatalogIds.IsStoredVndb(SourceId),
            "bangumi" => CatalogIds.IsStoredNumber(SourceId),
            _ => false
        };

        if (!validId || Work == null || Work.Id != Source + ":" + SourceId ||
            Work.References.Count(reference => reference.Source == Source && reference.Id == SourceId) != 1 ||
            Fields.IsDefaultOrEmpty || Fields.Length > MetadataMix.AvailableFields.Length ||
            Fields.Any(field => !MetadataMix.AvailableFields.Contains(field)) ||
            Fields.Distinct().Count() != Fields.Length)
            throw new InvalidDataException("资料源字段配置无效。");
    }
}

public sealed record MetadataMix(WorkMetadata? Base, ImmutableArray<MetadataSourceLayer> Layers)
{
    public static bool SameSources(MetadataMix? left, MetadataMix? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || !WorkMetadata.SameLibraryFacts(left.Base, right.Base)
            || left.Layers.Length != right.Layers.Length)
            return false;
        for (int i = 0; i < left.Layers.Length; i++)
            if (!left.Layers[i].SameContent(right.Layers[i])) return false;
        return true;
    }

    public static readonly ImmutableArray<string> AvailableFields =
        ["description", "releaseDate", "developers", "tags", "ratings", "characters", "cover"];

    internal void Validate()
    {
        if (Layers.IsDefault || Layers.Length > 2 || Layers.Any(layer => layer == null) ||
            Layers.Select(layer => layer.Source).Distinct().Count() != Layers.Length)
            throw new InvalidDataException("资料源配置无效。");
        foreach (var layer in Layers) layer.Validate();
    }
}
