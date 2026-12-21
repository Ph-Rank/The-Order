namespace TheOrder.Platform.Windows;

public sealed partial class IsolatedMediaIdentityDecisions
{
    public Task<MediaUserLinks> ReadLinksAsync(MediaIdentityContext source, CancellationToken cancellation)
    {
        if (!source.IsValid) throw new InvalidDataException("相关作品来源无效。");
        return Run((root, profile) => Task.FromResult(ReadLinks(root, profile, source, out _)), cancellation);
    }

    private MediaUserLinks ReadLinks(string root, NativeProfileStore profile, MediaIdentityContext source,
        out ProfileDataFile<MediaUserLinks> file)
    {
        var key = "user-links-" + source.Anchor.Key;
        file = new(profile, Path.Combine(root, key + ".json"), "user-links", key, MaximumBytes, "关联", persistenceProbe);
        var value = file.Value ?? MediaUserLinks.Empty(source.Anchor);
        if (!MediaUserLinkRules.Valid(value) || value.Anchor != source.Anchor)
            throw new IOException("相关作品记录无法验证，原文件保留。");
        return value;
    }

    public Task<MediaUserLinks> ChangeLinkAsync(MediaIdentityContext source, MediaUserLink? link,
        MediaIdentityReference target, long expectedRevision, CancellationToken cancellation)
    {
        if (!source.IsValid) throw new InvalidDataException("相关作品来源无效。");
        return Run(async (root, profile) =>
        {
            var next = MediaUserLinkRules.Apply(ReadLinks(root, profile, source, out var file), link,
                target, expectedRevision);
            await file.ReplaceAsync(next, cancellation).ConfigureAwait(false);
            return next;
        }, cancellation);
    }

    public Task<MediaIdentityDecisionDocument> ResetAsync(MediaIdentityContext source, long expectedRevision,
        CancellationToken cancellation)
    {
        if (!source.IsValid) throw new InvalidDataException("跨站关联来源无效。");
        return Run(async (root, profile) =>
        {
            var current = ReadDocument(root, profile, source.Anchor, out var file)
                ?? MediaIdentityDecisionDocument.Empty(source.Anchor);
            var next = MediaIdentityDecisionRules.Reset(current, expectedRevision);
            await file.ReplaceAsync(next, cancellation).ConfigureAwait(false);
            return next;
        }, cancellation);
    }
}
