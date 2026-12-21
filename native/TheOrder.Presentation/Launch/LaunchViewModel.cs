using System.Collections.Immutable;

namespace TheOrder.Presentation;

public sealed record LaunchInstallationItem(string Id, string Label);

// All members except service notifications are driven on the presentation thread.
// Background tracking is owned by Application and survives page navigation.
public sealed class LaunchViewModel(Func<string, CancellationToken, Task<LaunchEntry>> capture, ILaunchCommands service,
    Func<CancellationToken, Task<IllusoryBodyPreference?>>? readUpscaling = null) : ObservableState, IAsyncDisposable
{
    private readonly IAsyncDisposable? ownedService;

    public LaunchViewModel(Func<string, CancellationToken, Task<LaunchEntry>> capture, GameLaunchService service)
        : this(capture, (ILaunchCommands)service)
    {
        ownedService = service;
    }

    private readonly ViewOperations operations = new();
    private readonly PageRequest selection = new();
    private CancellationTokenSource? launching, observation;
    private LaunchEntry? entry;
    private LaunchPreparation? prepared;

    public long SelectionVersion => selection.Version;
    private bool confirming;
    private LaunchStatus? last;
    private IllusoryBodyPreference? illusoryBody;
    private bool? upscaleChoice;

    public string? GameId => entry?.Identity.GameId;
    public string? SelectedInstallationId { get; private set; }
    public ImmutableArray<LaunchInstallationItem> Installations { get; private set; } = [];
    public string Message { get; private set; } = UiText.Get("选择本地安装。");
    public string DetailNotice { get; private set; } = "";
    public string Position { get; private set; } = "";
    public LaunchStatus Runtime => service.Status;
    public LaunchOutcome? LastRequestOutcome { get; private set; }
    public LaunchOutcome Availability => prepared?.Outcome ?? LaunchOutcome.InstallationMissing;
    public bool Busy => confirming || launching is not null;
    public bool CanLaunch => !operations.Stopped && !Busy && prepared?.Outcome == LaunchOutcome.Ready;
    public bool CanActivate => !operations.Stopped && !Busy && entry is { Installations.IsEmpty: false };
    public bool PositionChanged => prepared?.Outcome == LaunchOutcome.StaleInstallation &&
        prepared.Snapshot is not null;
    public bool CanConfirm => !operations.Stopped && !Busy && prepared?.Snapshot is not null &&
        prepared.Outcome is LaunchOutcome.PositionReviewRequired or LaunchOutcome.StaleInstallation;
    public bool CanCancel => launching is { IsCancellationRequested: false };
    private bool UpscalingAvailable => illusoryBody is not null || prepared?.Snapshot?.ScalingTool is not null;
    public bool CanChooseUpscaling => CanActivate && UpscalingAvailable;

    public bool UseUpscaling
    {
        get => UpscalingAvailable && upscaleChoice != false;
        set
        {
            if (!CanChooseUpscaling || value == UseUpscaling) return;
            upscaleChoice = value;
            Notify();
        }
    }

    public IllusoryBodyPreference? SelectedIllusoryBody => UseUpscaling ? illusoryBody : null;
    private bool SuppressLegacyScaling => illusoryBody is not null || upscaleChoice == false;

    public Task<bool> RefreshAsync() => GameId is { } id
        ? OpenAsync(id, SelectedInstallationId)
        : Task.FromResult(false);

    public Task<bool> OpenAsync(string gameId, string? selectedInstallation = null) => operations.Run(async () =>
    {
        bool opened = false;
        await selection.RunAsync(async token =>
        {
            var choice = GameId == gameId ? upscaleChoice : null;
            ResetEntry();
            token.ThrowIfCancellationRequested();
            var loaded = await capture(gameId, token);
            token.ThrowIfCancellationRequested();
            var plugin = loaded.Installations.IsEmpty || readUpscaling is null ? null : await readUpscaling(token);
            token.ThrowIfCancellationRequested();
            entry = loaded;
            illusoryBody = plugin;
            upscaleChoice = choice;
            Installations = loaded.Installations.Select(i => new LaunchInstallationItem(i.Id,
                (i.Id == loaded.Preferred ? UiText.Get("首选 · ") : "") + i.Folder)).ToImmutableArray();
            SelectedInstallationId = LaunchSelection.Select(loaded, selectedInstallation)?.Id
                ?? LaunchSelection.Select(loaded)?.Id;
            await PrepareCore(token);
        }, error =>
        {
            opened = error is null;
            if (error is not null and not OperationCanceledException)
            {
                SetMessage(UiText.Get("无法读取启动安装，请重新打开详情。"));
                Notify();
            }
        }, operations.Token);
        return opened;
    });

    public Task SelectAsync(string? installationId) => operations.Run(() =>
    {
        if (entry is null || installationId == SelectedInstallationId) return Task.CompletedTask;
        SelectedInstallationId = installationId;
        prepared = null;
        Position = "";
        return selection.RunAsync(PrepareCore, _ => { }, operations.Token, handles: _ => false);
    });

    private async Task PrepareCore(CancellationToken token)
    {
        var id = GameId;
        if (id is null || SelectedInstallationId is null)
        {
            SetMessage(UiText.Get("没有默认启动安装，请明确选择一项。"), Installations.Length > 0);
            Notify();
            return;
        }
        var intent = SelectionVersion;
        SetMessage(UiText.Get("正在核对启动位置…"), showInDetails: false);
        Notify();
        if (intent != SelectionVersion || token.IsCancellationRequested) return;
        var value = await service.PrepareAsync(new(id, SelectedInstallationId, illusoryBody is not null), token);
        if (intent != SelectionVersion || token.IsCancellationRequested) return;
        prepared = value;
        SetMessage(value.Message, value.Outcome != LaunchOutcome.Ready);
        Position = value.Snapshot is { } s ? UiText.Get("启动文件：") + s.Installation.Executable + UiText
            .Get("\n工作目录：") + s.WorkingDirectory.StoredPath
            + (s.ExplicitWorkingDirectory
                ? UiText.Get("（明确指定）")
                : UiText.Get("（程序所在目录）")) + UiText.Get("\n参数：") + System.Text.Json.JsonSerializer
                    .Serialize(s.Installation.Arguments) : "";
        last = null;
        Refresh();
        Notify();
    }

    public Task ConfirmAsync() => operations.Run(async () =>
    {
        if (!CanConfirm || prepared?.Snapshot is not { } snapshot) return;
        var intent = SelectionVersion;
        confirming = true;
        Notify();
        try
        {
            if (intent != SelectionVersion) return;
            await service.ConfirmPositionAsync(snapshot, operations.Token);
            if (intent == SelectionVersion) await PrepareCore(operations.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is StaleLibraryRequestException or InvalidDataException
            || error is LaunchValidationException { Outcome: LaunchOutcome.StaleInstallation })
        {
            // A saved edit may retire this page's snapshot. Re-read it for a NEW explicit
            // confirmation; never approve a changed target or retry a launch implicitly.
            if (intent == SelectionVersion)
            {
                if (await RefreshAsync() && !operations.Stopped && prepared?.Snapshot is not null)
                    SetMessage(UiText.Get("启动位置或设置已变化，已重新读取。请核对后再次确认。"));
            }
        }
        catch (LaunchValidationException error)
        {
            if (intent == SelectionVersion) SetMessage(error.Message);
        }
        catch (UnauthorizedAccessException)
        {
            if (intent == SelectionVersion) SetMessage(UiText.Get("无法写入本机启动位置记录，请检查资料目录的访问权限后重试。"));
        }
        catch (Exception)
        {
            if (intent == SelectionVersion) SetMessage(UiText.Get("位置未能保存或已经变化，请重新核对。"));
        }
        finally
        {
            confirming = false;
            Notify();
        }
    });

    public Task<LaunchStatus?> LaunchAsync() => operations.Run(async () =>
    {
        if (!CanLaunch || GameId is not { } id) return null;
        var intent = SelectionVersion;
        var request = new LaunchRequest(id, SelectedInstallationId, SuppressLegacyScaling);
        var previous = service.Status.Snapshot?.OperationId;
        launching = CancellationTokenSource.CreateLinkedTokenSource(operations.Token);
        try
        {
            Notify();
            LaunchStatus result;
            try
            {
                result = await service.LaunchAsync(request, launching.Token);
            }
            catch (Exception)
            {
                var runtime = service.Status;
                result = runtime.ProcessCreated && runtime.Snapshot is { } started &&
                    started.OperationId != previous && started.Game.GameId == id
                    ? runtime with
                    {
                        Outcome = LaunchOutcome.StartedButTrackingLimited,
                        Message = UiText.Get("程序已启动，状态显示受限；请勿重复启动。")
                    }
                    : new(LaunchOutcome.LaunchFailed, ProcessTrackingState.None, null, null, null,
                        UiText.Get("启动请求未完成。"));
            }
            // Only a newly created process takes over the previous observation.
            if (result.ProcessCreated)
            {
                observation?.Dispose();
                observation = launching;
            }
            LastRequestOutcome = result.Outcome;
            if (!operations.Stopped && intent == SelectionVersion)
            {
                SetMessage(result.Message);
                last = result;
            }
            return result;
        }
        finally
        {
            if (launching != observation) launching.Dispose();
            launching = null;
            Notify();
        }
    });

    public void Cancel()
    {
        if (operations.Stopped) return;
        (launching ?? observation)?.Cancel();
        Notify();
    }

    public void Refresh()
    {
        if (operations.Stopped) return;
        var value = service.Status;
        if (ReferenceEquals(last, value)) return;
        last = value;
        if (value.Snapshot?.Game == entry?.Identity && entry is not null)
        {
            SetMessage(value.Message);
            Notify();
        }
    }

    public void Leave()
    {
        if (operations.Stopped) return; // The drained WinUI window may unload after host disposal.
        if (selection.Cancel()) ResetEntry();
    }

    private void ResetEntry()
    {
        entry = null;
        prepared = null;
        Installations = [];
        SelectedInstallationId = null;
        illusoryBody = null;
        upscaleChoice = null;
        Position = "";
        SetMessage(UiText.Get("选择本地安装。"), showInDetails: false);
        last = null;
        Notify();
    }

    private void SetMessage(string message, bool showInDetails = true)
    {
        Message = message;
        DetailNotice = showInDetails ? message : "";
    }

    private void Notify()
    {
        if (!operations.Stopped) Changed("");
    }

    public async ValueTask DisposeAsync()
    {
        if (operations.Stopped) return;
        await operations.DisposeAsync();
        if (ownedService is not null) await ownedService.DisposeAsync();
        observation?.Dispose();
    }
}
