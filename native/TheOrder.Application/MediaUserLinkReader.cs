namespace TheOrder.Application;

public interface IMediaUserLinkReader
{
    Task<MediaUserLinks> ReadUserLinksAsync(MediaIdentityContext source, CancellationToken cancellation);
    Task<MediaUserLinks> ChangeUserLinkAsync(MediaIdentityContext source, MediaUserLink? link, MediaIdentityReference target,
        long expectedRevision, CancellationToken cancellation);
    Task RestoreAutomaticAsync(MediaIdentityContext source, CancellationToken cancellation);
}

// AniList and MusicBrainz use the same revisioned store for user choices.
// Each provider validates its own identity and supplies its own evidence.
public abstract class MediaUserLinkService : IMediaUserLinkReader
{
    private readonly IMediaIdentityDecisions decisions;
    private readonly string invalidIdentity;
    private readonly Func<DateTimeOffset>? clock;

    private protected MediaUserLinkService(IMediaIdentityDecisions? store, IMediaIdentityDecisionOwner? owner,
        Func<DateTimeOffset>? clock, string invalidIdentity)
    {
        decisions = store ?? owner?.IdentityDecisions ?? new SessionMediaIdentityDecisions();
        this.clock = clock;
        this.invalidIdentity = invalidIdentity;
    }

    private protected DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;
    private protected async Task<MediaIdentityDecisionDocument> ReadDecisions(MediaIdentityContext context, CancellationToken cancellation)
    {
        var saved = await decisions.ReadAsync(context, cancellation).ConfigureAwait(false);
        if (!MediaIdentityDecisionRules.Valid(saved) || saved.Anchor != context.Anchor) throw new IOException(invalidIdentity);
        return saved;
    }

    private protected async Task SetDecisionAsync(MediaIdentityContext context, MediaIdentityReference target, MediaIdentityDecisionKind kind,
        string format, string? parentId, string evidence, CancellationToken cancellation)
    {
        var saved = await ReadDecisions(context, cancellation).ConfigureAwait(false);
        var decision = new MediaIdentityDecision(target, kind, context, format, parentId, Now, MediaIdentityDecisionOrigin.User, evidence);
        await decisions.ApplyAsync(decision, saved.Revision, cancellation).ConfigureAwait(false);
    }

    private protected async Task RevokeDecisionAsync(MediaIdentityContext context, string expectedId, string changedMessage,
        string evidence, CancellationToken cancellation)
    {
        var saved = await ReadDecisions(context, cancellation).ConfigureAwait(false);
        if (saved.Confirmed is not { } selected || selected.Target.Id != expectedId) throw new IOException(changedMessage);
        var rejected = selected with { Kind = MediaIdentityDecisionKind.Rejected, Context = context,
            DecidedAtUtc = Now, Origin = MediaIdentityDecisionOrigin.User, Evidence = evidence };
        await decisions.ApplyAsync(rejected, saved.Revision, cancellation).ConfigureAwait(false);
    }

    public Task<MediaUserLinks> ReadUserLinksAsync(MediaIdentityContext source, CancellationToken cancellation) =>
        decisions.ReadLinksAsync(source, cancellation);

    public Task<MediaUserLinks> ChangeUserLinkAsync(MediaIdentityContext source, MediaUserLink? link, MediaIdentityReference target,
        long expectedRevision, CancellationToken cancellation) => decisions.ChangeLinkAsync(source, link, target, expectedRevision, cancellation);

    public async Task RestoreAutomaticAsync(MediaIdentityContext source, CancellationToken cancellation)
    {
        var saved = await ReadDecisions(source, cancellation).ConfigureAwait(false);
        await decisions.ResetAsync(source, saved.Revision, cancellation).ConfigureAwait(false);
    }
}
