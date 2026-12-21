using System.Collections.Immutable;

namespace TheOrder.Presentation;

public sealed partial class WorkspaceViewModel
{
    private readonly ViewCommand write = new();
    public bool IsSaving => write.Busy;
    public ClientResult? PersistenceResult { get; private set; }
    public RefreshOutcome LastRefresh { get; private set; }
    public event Action<ImmutableArray<CollectionEdit>>? CollectionEdited;

    public Task<ClientResult> SaveAsync()
    {
        if (!CanSave || Draft is null)
            return Task.FromResult(new ClientResult(ClientOutcome.ReadOnly, IsReadOnly
                ? CapabilityMessage
                : UiText.Get("没有可保存的修改。")));
        var source = Draft.Source;
        var input = Draft.Input;
        return RunMutationAsync(token => client.SaveAsync(source, input, token), source.Id);
    }

    // Library dialogs own their Draft without changing the page or the detail selection.
    public async Task<PersonalDraft?> LoadPersonalEditAsync(string id)
    {
        if (Page != WorkspacePage.Library || !CanEdit || IsDirty) return null;
        try
        {
            var details = await client.DetailsAsync(id, lifetime.Token);
            return Page == WorkspacePage.Library && CanEdit && !IsDirty ? new(details) : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            if (!disposed) ReportUnexpected();
            return null;
        }
    }

    public Task<ClientResult> SavePersonalEditAsync(PersonalDraft edit)
    {
        if (Page != WorkspacePage.Library)
            return Task.FromResult(new ClientResult(ClientOutcome.Conflict, UiText.Get("页面已变化，请返回书架后重新编辑。")));
        var source = edit.Source;
        var input = edit.Input;
        return ApplyLibraryChangeAsync(token => client.SaveAsync(source, input, token));
    }

    private Task<ClientResult> StartBatchAsync(Func<CancellationToken, Task<ClientResult>> mutation)
    {
        if (!CanEdit || IsDirty)
            return Task.FromResult(new ClientResult(ClientOutcome.ReadOnly, UiText.Get("当前不能批量编辑，请先处理详情草稿。")));
        return RunMutationAsync(mutation);
    }

    public Task<ClientResult> EditFoldersAsync(LibrarySnapshot expected, ShelfFolderEdit edit) =>
        StartBatchAsync(async token =>
        {
            var receipt = await client.EditFoldersAsync(expected, edit, token);
            if (receipt.IsCommitted && edit is ShelfFolderEdit.Delete deleted && requestedFolder == deleted.Id)
            {
                var parent = expected.Folders.Single(f => f.Id == deleted.Id).ParentId;
                requestedFolder = parent == Guid.Empty ? null : parent;
            }
            return receipt;
        });

    public Task<ClientResult> BatchAsync(ImmutableArray<string> ids, BulkPersonalPatch patch) =>
        StartBatchAsync(token => client.BatchAsync(ids, patch, token));

    public Task<ClientResult> ApplyBatchAsync(ImmutableArray<string> ids, Change<string> status, Change<bool> favorite,
        string categoriesText, string tagsText, bool remove, string ratingText = "",
        Change<ImmutableArray<string>> aspectScores = default) => StartBatchAsync(async token =>
    {
        var patch = await Task.Run(() =>
        {
            beforeBatchParse?.Invoke();
            return BulkPersonalPatch.Parse(status, favorite, categoriesText, tagsText, remove,
                ratingText, aspectScores);
        }, token);
        token.ThrowIfCancellationRequested();
        return await client.BatchAsync(ids, patch, token);
    });

    // Every write, including recognition, imports and catalog changes, uses this slot.
    // Only SaveAsync may submit an open, dirty Details draft.
    public Task<ClientResult> ApplyLibraryChangeAsync(Func<CancellationToken, Task<ClientResult>> operation,
        string? detailId = null, bool preserveSelection = false, CancellationToken cancellation = default)
    {
        if (!CanEdit || IsDirty)
            return Task.FromResult(new ClientResult(ClientOutcome.ReadOnly, UiText.Get("请先处理个人资料草稿，或等待当前操作完成。")));
        return RunMutationAsync(operation, detailId, preserveSelection, cancellation);
    }

    public void CancelPendingOperation() => write.Cancel();

    // Closing waits for preprocessing, durable commit AND projection refresh. Only
    // the first two take the caller's token. Never turn a saved edit into "retry".
    private Task<ClientResult> RunMutationAsync(Func<CancellationToken, Task<ClientResult>> operation,
        string? detailId = null, bool preserveSelection = false, CancellationToken cancellation = default)
    {
        return write.SubmitAsync(async token =>
        {
            Changed(nameof(IsSaving));
            StateChanged();
            PersistenceResult = null;
            LastRefresh = RefreshOutcome.None;
            detail.Cancel();
            Changed(nameof(IsDetailsLoading));

            ClientResult receipt;
            try
            {
                receipt = await operation(token);
            }
            catch (OperationCanceledException)
            {
                return Report(new(ClientOutcome.Cancelled, detailId is null
                    ? UiText.Get("批量修改已在提交前取消，未写入本次修改。")
                    : UiText.Get("提交前已取消，草稿已保留。")));
            }
            catch (InvalidDataException e)
            {
                return Report(new(ClientOutcome.ValidationFailure, e.Message));
            }
            catch (Exception)
            {
                ReportUnexpected();
                return Notice;
            }

            PersistenceResult = receipt;
            if (disposed) return receipt;
            Report(receipt);
            if (receipt.IsCommitted) await RefreshAfterCommitAsync(receipt, detailId, preserveSelection);
            return receipt;
        }, WriteFinished, cancellation);
    }

    private void WriteFinished()
    {
        Changed(nameof(IsSaving));
        Changed(nameof(PersistenceResult));
        Changed(nameof(LastRefresh));
        StateChanged();
    }

    private async Task RefreshAfterCommitAsync(ClientResult receipt, string? detailId, bool preserveSelection)
    {
        var message = receipt.Message;
        if (!receipt.CollectionEdits.IsEmpty)
        {
            try
            {
                CollectionEdited?.Invoke(receipt.CollectionEdits);
            }
            catch (Exception)
            {
                message += UiText.Get(" 修改已经保存，但未能通知收藏同步，请检查同步状态。");
            }
        }

        // Tools for B can run while A is open. Only retire the matching Draft,
        // even if we cannot read its new version.
        var detailFailed = false;
        if (Page == WorkspacePage.Details && detailId is not null && detailId == SelectedId)
        {
            SetDraft(null);
            try
            {
                var updated = await client.DetailsAsync(detailId, lifetime.Token);
                if (!disposed) SetDraft(new(updated));
            }
            catch (Exception)
            {
                detailFailed = true;
            }
        }
        var refresh = await SearchCoreAsync(reportFailure: false, preserveSelection: preserveSelection);
        LastRefresh = detailFailed ? RefreshOutcome.Failed : refresh;
        if (LastRefresh == RefreshOutcome.Failed)
            message += UiText.Get(" 界面刷新失败；修改已经保存，请重新读取，不要重复提交。");
        if (!disposed && message != receipt.Message) Report(new(ClientOutcome.CommittedWithWarning, message));
    }
}
