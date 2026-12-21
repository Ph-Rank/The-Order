using System.Collections.Immutable;

namespace TheOrder.Presentation;

public sealed partial class RecognitionViewModel
{
    private MediaUserLinks? manualChoices;
    private long manualChoicesVersion;

    public ImmutableArray<MediaUserLink> ManualPendingChoices => manualChoices?.Items ?? [];
    public bool CanSaveManualPending => !operations.Stopped && !busy && HasSelection &&
        SelectedGameId is not null && NextMoeProtocol.TryParseWork(ManualId, out _);

    private async Task LoadManualChoicesAsync(string game, long version)
    {
        try
        {
            var result = await identityDecisions.ReadLinksAsync(MediaIdentityContext.ForLibraryEntry(game),
                operations.Token);
            if (SelectedGameId == game && version == manualChoicesVersion)
            {
                manualChoices = result;
                Changed(nameof(ManualPendingChoices));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (SelectedGameId == game && version == manualChoicesVersion)
            {
                Message = "待核验选择暂时无法读取，原记录保留。";
                NotifyAll();
            }
        }
    }

    public Task SaveManualPendingAsync()
    {
        if (!CanSaveManualPending || SelectedGameId is not { } game ||
            !NextMoeProtocol.TryParseWork(ManualId, out var id))
            return Task.CompletedTask;
        var source = MediaIdentityContext.ForLibraryEntry(game);
        var link = new MediaUserLink(source, new("NextMoe", "Work", id), MediaUserLinkState.Pending,
            "待核验目录作品 · " + id, "GAME", "RELATED", "尚未读取完整作品，不用于自动识别或资料融合", DateTimeOffset.UtcNow);
        return ChangePendingAsync(game, link.Target, link);
    }

    public Task RemoveManualPendingAsync(MediaUserLink link) =>
        !busy && SelectedGameId is { } game && manualChoices?.Items.Contains(link) == true
            ? ChangePendingAsync(game, link.Target, null) : Task.CompletedTask;

    private Task ChangePendingAsync(string game, MediaIdentityReference target, MediaUserLink? link) =>
        Track(async () =>
        {
            var current = manualChoices;
            var version = ++manualChoicesVersion;
            busy = true;
            NotifyAll();
            try
            {
                var source = MediaIdentityContext.ForLibraryEntry(game);
                current ??= await identityDecisions.ReadLinksAsync(source, operations.Token);
                var saved = await identityDecisions.ChangeLinkAsync(source, link, target, current.Revision,
                    operations.Token);
                if (SelectedGameId != game || version != manualChoicesVersion) return;
                manualChoices = saved;
                Message = link is null ? "已移除待核验选择。" : "已保存待核验选择；读取成功后仍需明确确认关联。";
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
                NotSupportedException)
            {
                if (SelectedGameId == game && version == manualChoicesVersion)
                    Message = link is null ? "待核验选择未能移除，请重试。" : "待核验选择未能保存，原关联保留。";
            }
            finally
            {
                busy = false;
                NotifyAll();
            }
        });
}
