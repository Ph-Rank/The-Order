namespace TheOrder.Application;

// AniList and MusicBrainz use the same revisioned store for user choices.
// Each provider validates its own identity and supplies its own evidence.
public abstract class MediaUserLinkService(IMediaIdentityDecisions decisions, Func<DateTimeOffset>? clock,
    string invalidIdentity)
{
    private protected DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    private protected async Task<MediaIdentityDecisionDocument> ReadDecisions(MediaIdentityContext context,
        CancellationToken cancellation)
    {
        var saved = await decisions.ReadAsync(context, cancellation).ConfigureAwait(false);
        if (!MediaIdentityDecisionRules.Valid(saved) || saved.Anchor != context.Anchor)
            throw new IOException(invalidIdentity);
        return saved;
    }

    private protected async Task<MediaIdentityDecisionDocument> SetDecisionAsync(MediaIdentityContext context,
        MediaIdentityReference target, MediaIdentityDecisionKind kind,
        string format, string? parentId, string evidence, long expectedRevision, CancellationToken cancellation)
    {
        // With no stored revision, import any matching legacy choice before the first write.
        // A concurrent edit must still satisfy the reviewed revision in the atomic store.
        if (expectedRevision == 0) await ReadDecisions(context, cancellation).ConfigureAwait(false);
        var decision = new MediaIdentityDecision(target, kind, context, format, parentId, Now,
            MediaIdentityDecisionOrigin.User, evidence);
        return await decisions.ApplyAsync(decision, expectedRevision, cancellation).ConfigureAwait(false);
    }

    private protected async Task<MediaIdentityDecisionDocument> RevokeDecisionAsync(MediaIdentityContext context,
        string expectedId, string changedMessage,
        string evidence, long expectedRevision, CancellationToken cancellation)
    {
        var saved = await ReadDecisions(context, cancellation).ConfigureAwait(false);
        if (expectedRevision != saved.Revision) throw new MediaDecisionConflict();
        if (saved.Confirmed is not { } selected || selected.Target.Id != expectedId)
            throw new IOException(changedMessage);
        var rejected = selected with
        {
            Kind = MediaIdentityDecisionKind.Rejected,
            Context = context,
            DecidedAtUtc = Now,
            Origin = MediaIdentityDecisionOrigin.User,
            Evidence = evidence
        };
        return await decisions.ApplyAsync(rejected, saved.Revision, cancellation).ConfigureAwait(false);
    }

    public Task<MediaUserLinks> ReadUserLinksAsync(MediaIdentityContext source, CancellationToken cancellation) =>
        decisions.ReadLinksAsync(source, cancellation);

    public Task<MediaUserLinks> ChangeUserLinkAsync(MediaIdentityContext source, MediaUserLink? link,
        MediaIdentityReference target,
        long expectedRevision, CancellationToken cancellation) =>
            decisions.ChangeLinkAsync(source, link, target, expectedRevision, cancellation);

    public Task<MediaIdentityDecisionDocument> RestoreAutomaticAsync(MediaIdentityContext source,
        long expectedRevision, CancellationToken cancellation) =>
        decisions.ResetAsync(source, expectedRevision, cancellation);
}
