using TheOrder.Application.Playground;

namespace TheOrder.WinUI.Views;

public sealed partial class PlaygroundView
{
    private readonly record struct OptionsOwner(ConversationDraft Draft, int Navigation);

    private Task optionsSaveTail = Task.CompletedTask;

    private OptionsOwner CaptureOptionsOwner() => new(activeDraft, navigationGeneration);

    private bool IsCurrentOptionsOwner(OptionsOwner owner) => !disposed && owner.Draft == activeDraft
        && owner.Navigation == navigationGeneration && (activeDraft.Id is null || Current is not null);

    private Task SaveOptionsAsync(Guid? conversation, PlaygroundConversationOptions options)
    {
        if (conversation is not { } id || disposed) return Task.CompletedTask;
        var previous = optionsSaveTail;
        return optionsSaveTail = SaveAfterAsync();

        async Task SaveAfterAsync()
        {
            // The owner and value are captured before any await. A slow save
            // cannot read the next selected conversation or overtake a newer edit.
            try
            {
                await previous;
            }
            catch { /* Its caller retains and reports that draft. */ }
            if (disposed) return;
            var saved = service.Snapshot.Conversations.FirstOrDefault(c => c.Id == id);
            if (saved is not null && saved.Options != options)
                await service.UpdateConversationAsync(id, options, lifetime.Token);
        }
    }

    private async Task ApplyOptionsAsync()
    {
        var owner = CaptureOptionsOwner();
        var options = owner.Draft.Options;
        await SaveOptionsAsync(owner.Draft.Id, options);
        if (IsCurrentOptionsOwner(owner)) UpdateConnectionStatus();
    }

    private void SaveOutgoingOptions()
    {
        if (Current is { } current && current.Options != Draft)
            _ = SaveOutgoingOptionsAsync(current.Id, Draft);
    }

    private async Task SaveOutgoingOptionsAsync(Guid id, PlaygroundConversationOptions options)
    {
        try
        {
            await SaveOptionsAsync(id, options);
        }
        catch (OperationCanceledException) { }
        catch
        {
            // The target conversation is already displayed. Keep the outgoing
            // draft in its own slot instead of leaving a new row with old controls.
            if (!disposed) ShowError("会话设置暂未保存，草稿已保留；可以稍后重试。");
        }
    }

    private void InvalidateOptionsNavigation()
    {
        credentialRead.Cancel();
        modelRead.Cancel();
        modelPicker?.Dialog.Hide();
        authorizedConnection = null;
        chatGptLabel = null;
    }
}
