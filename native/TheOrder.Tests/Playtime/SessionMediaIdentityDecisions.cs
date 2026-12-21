using TheOrder.Application;

namespace TheOrder.Tests;

// Only tests may substitute ephemeral choices for the profile's durable decisions.
internal class SessionMediaIdentityDecisions(Func<bool>? refuse = null) : IMediaIdentityDecisions
{
    private readonly object gate = new();
    private readonly Dictionary<MediaIdentityAnchor, MediaIdentityDecisionDocument> documents = [];
    private readonly Dictionary<MediaIdentityAnchor, MediaUserLinks> links = [];

    private static MediaIdentityAnchor Checked(MediaIdentityContext source, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return source.IsValid ? source.Anchor : throw new InvalidDataException();
    }

    private MediaIdentityDecisionDocument Document(MediaIdentityAnchor key) => documents.GetValueOrDefault(key) ??
        MediaIdentityDecisionDocument.Empty(key);

    private MediaUserLinks Links(MediaIdentityAnchor key) => links.GetValueOrDefault(key) ?? MediaUserLinks.Empty(key);

    public Task<MediaIdentityDecisionDocument> ReadAsync(MediaIdentityContext source, CancellationToken cancellation)
    {
        lock (gate) return Task.FromResult(Document(Checked(source, cancellation)));
    }

    public Task<MediaIdentityDecisionDocument> ApplyAsync(MediaIdentityDecision decision,
        long expectedRevision, CancellationToken cancellation)
    {
        if (refuse?.Invoke() == true) throw new IOException("合成用户关联存储不可写");
        var key = Checked(decision.Context, cancellation);
        lock (gate)
            return Task.FromResult(documents[key] = MediaIdentityDecisionRules
                .Apply(Document(key), decision, expectedRevision));
    }

    public Task<MediaIdentityDecisionDocument> ResetAsync(MediaIdentityContext source, long expectedRevision,
        CancellationToken cancellation)
    {
        var key = Checked(source, cancellation);
        lock (gate)
            return Task.FromResult(documents[key] = MediaIdentityDecisionRules.Reset(Document(key), expectedRevision));
    }

    public virtual Task<MediaUserLinks> ReadLinksAsync(MediaIdentityContext source, CancellationToken cancellation)
    {
        lock (gate) return Task.FromResult(Links(Checked(source, cancellation)));
    }

    public Task<MediaUserLinks> ChangeLinkAsync(MediaIdentityContext source, MediaUserLink? link,
        MediaIdentityReference target, long expectedRevision, CancellationToken cancellation)
    {
        var key = Checked(source, cancellation);
        lock (gate)
            return Task.FromResult(links[key] = MediaUserLinkRules.Apply(Links(key), link, target, expectedRevision));
    }
}
