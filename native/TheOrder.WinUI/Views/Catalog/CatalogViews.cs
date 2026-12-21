using TheOrder.Domain;
using TheOrder.Infrastructure.Online;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

// Details and Discover share readers and the current account, never a visual tree,
// navigation history, selection, cancellation token or captured credential.
public sealed class CatalogViews(CatalogBrowseClient browse, CatalogPresentationService presentations,
    IImagePipeline images, OfflineLibraryClient library, OnlineViewModel online,
    RelatedMediaReaders media,
    IBangumiRelationsReader relations, IRelatedSemanticReader semantics, BangumiAccessContext bangumi,
    GameVideoReader videos, IMediaIdentityDecisions decisions)
{
    internal OnlineViewModel Online => online;
    internal CatalogBrowseClient Browse => browse;
    internal CatalogPresentationService Presentations => presentations;
    internal IImagePipeline Images => images;
    internal LibrarySnapshot? Library => library.CurrentSnapshot;
    internal long Generation => online.AuthGeneration;
    internal string BangumiScope => bangumi.Capture().Scope;

    internal void Bind(CatalogContentView content, Func<CatalogEntityRef, Task> navigate, Func<string, Task> open)
        => content.Configure(images, browse.Metadata, () => online.AuthGeneration, navigate, open);

    internal BangumiRelatedView Related(Func<string, Task> open, Func<BangumiRelationIdentity, bool> current,
        Func<RelatedWorkCard, Task> mediaDetail, Func<RelatedWorkCard, Task> catalogDetail)
        => new(relations, semantics, browse.Metadata, images, open, current, mediaDetail, catalogDetail);

    internal RelatedMediaDetailView Media(Func<string, Task> open) => new(media, images, open);
    internal GameVideoView Videos() => new(videos, decisions);
}
