using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using TheOrder.Application.Playground;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class PlaygroundView
{
    private sealed record ModelCatalogue(ImmutableArray<PlaygroundModel> Models, int? RawCount = null,
        string? Error = null);

    private readonly Dictionary<PlaygroundModelSource, ModelCatalogue> modelCatalogues = [];
    private readonly PageRequest credentialRead = new();
    private PlaygroundModelSource? authorizedConnection;

    private bool CredentialAvailable => authorizedConnection == Draft.ModelSource;
    private readonly PageRequest modelRead = new();

    private bool ModelsLoading => modelRead.Pending;
    private int modelCredentialEpoch, handledModelCredentialEpoch;

    private PlaygroundModelSource ModelBinding => (CurrentPicker?.Preview ?? Draft).ModelSource;
    private bool CatalogueCredentialAvailable => CurrentPicker is { } picker
        ? picker.Credential == true
        : CredentialAvailable;
    private bool CanLoadModels => initialized && CatalogueCredentialAvailable &&
        PlaygroundAuthorizationPolicy.CanSend(service.Snapshot.Settings);
    private ImmutableArray<PlaygroundModel> CurrentModels =>
        modelCatalogues.GetValueOrDefault(ModelBinding)?.Models ?? [];

    private string ModelCatalogueStatus
    {
        get
        {
            if (ModelsLoading) return "正在读取模型目录…";
            var catalogue = modelCatalogues.GetValueOrDefault(ModelBinding);
            if (catalogue?.Error is { } message) return message;
            if (credentialRead.Pending) return "正在读取连接状态…";
            if (CurrentPicker is { Credential: null }) return "本机凭据暂不可读，可稍后重试。";
            if (!PlaygroundAuthorizationPolicy.CanSend(service.Snapshot.Settings)) return "尚未授予全局发送授权。";
            if (!CatalogueCredentialAvailable)
                return ModelBinding.Provider == PlaygroundProviderKind.ChatGPT
                    ? "请在「连接与授权 → OpenAI」中登录 ChatGPT 并授权使用额度。"
                    : "此连接尚未保存 API Key。";
            if (catalogue?.RawCount is null) return "尚未读取此连接的模型目录。";
            if (!catalogue.Models.IsEmpty) return "";
            return catalogue.RawCount == 0 ? "接口返回的模型目录为空。" : "目录中没有符合系列筛选的对话型号。";
        }
    }

    // The modal borrows the catalogue for its preview. Never publish a preview account
    // to the draft, or allow an earlier check to finish a later A -> B -> A selection.
    private Task RefreshCredentialAsync()
    {
        if (disposed || !initialized) return Task.CompletedTask;
        var owner = CaptureOptionsOwner();
        var binding = ModelBinding;
        var picker = CurrentPicker;
        bool available = false;
        string? label = null;
        return credentialRead.RunAsync(async token =>
        {
            if (picker is not null)
            {
                picker.Credential = false;
                picker.Populate();
            }
            else
            {
                authorizedConnection = null;
                chatGptLabel = null;
                UpdateConnectionStatus();
                UpdateActions();
            }

            if (binding.Provider != PlaygroundProviderKind.ChatGPT)
                available = await service.HasCredentialAsync(binding.Provider, binding.Endpoint, token);
            else if (chatGptAccounts is not null)
            {
                var accounts = await chatGptAccounts.ReadAccountsAsync(token);
                var account = accounts.Accounts.FirstOrDefault(a => a.ClientId == binding.Account);
                available = account?.PlanEnabled == true;
                label = account?.Label;
            }
        }, error =>
        {
            if (!IsCurrentOptionsOwner(owner) || binding != ModelBinding || picker != CurrentPicker)
                return;
            if (picker is not null)
            {
                picker.Credential = error is null ? available : null;
                picker.Populate();
            }
            else
            {
                authorizedConnection = available ? binding : null;
                chatGptLabel = label;
                UpdateConnectionStatus();
                UpdateActions();
                SyncModelCatalogue();
                AutomationProperties.SetHelpText(connect,
                    error is null ? "" : "本机凭据无法读取，请在连接设置中重新保存。");
            }
            if (available && !modelCatalogues.ContainsKey(binding)) _ = LoadModelsAsync();
        }, lifetime.Token);
    }

    private void InvalidateModelCatalogues()
    {
        handledModelCredentialEpoch = Volatile.Read(ref modelCredentialEpoch);
        modelRead.Cancel();
        modelCatalogues.Clear();
        SyncModelCatalogue();
        CurrentPicker?.Populate();
    }

    private void SyncModelCatalogue()
    {
        currentModelProvider.Text = ProviderName(Draft.Provider);
        var selectedModels = modelCatalogues.GetValueOrDefault(Draft.ModelSource)?.Models ?? [];
        currentModelTitle.Text = string.IsNullOrWhiteSpace(Draft.Model)
            ? "选择模型"
            : ModelDisplayName(Draft.Model, selectedModels.FirstOrDefault(x => x.Id == Draft.Model)?.Name);
        AutomationProperties.SetName(currentModel, "选择模型：" + currentModelTitle.Text);
    }

    private static string ModelDisplayName(string id, string? name)
    {
        bool sample = name?.StartsWith("[示例] ", StringComparison.Ordinal) == true;
        string supplied = sample ? name![5..] : name ?? id;
        if (supplied != id) return name ?? id;
        var gpt = System.Text.RegularExpressions.Regex.Match(id, @"^gpt-(\d+(?:\.\d+)?)-(luna|terra|sol|astra)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        string label = gpt.Success ? "GPT-" + gpt.Groups[1].Value + " " +
            System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(gpt.Groups[2].Value)
            : id is "deepseek-flash" ? "DeepSeek Flash" : id is "deepseek-v4-pro" ? "DeepSeek V4 Pro" : id;
        return sample ? "[示例] " + label : label;
    }

    private Task LoadModelsAsync()
    {
        if (ModelsLoading || !CanLoadModels) return Task.CompletedTask;
        var owner = CaptureOptionsOwner();
        var binding = ModelBinding;
        bool pickerRequest = CurrentPicker is not null;
        int epoch = Volatile.Read(ref modelCredentialEpoch);
        bool CurrentRequest() => IsCurrentOptionsOwner(owner) && binding == ModelBinding && CanLoadModels
            && epoch == Volatile.Read(ref modelCredentialEpoch);

        // A pending read is not a cache entry. The picker may reuse the result
        // without selecting a model on the user's behalf.
        return modelRead.RunAsync(async token =>
        {
            CurrentPicker?.Populate();
            var (count, latest) = await service.ListModelsAsync(binding, token);
            if (token.IsCancellationRequested || !CurrentRequest()) return;
            modelCatalogues[binding] = new(latest, count);
            if (pickerRequest || CurrentPicker is not null || !string.IsNullOrWhiteSpace(Draft.Model) ||
                latest.IsEmpty)
                return;
            var preferred = latest.FirstOrDefault(m => binding.Provider == PlaygroundProviderKind.OpenAI &&
                m.Id.Contains("sol", StringComparison.OrdinalIgnoreCase)
                || binding.Provider == PlaygroundProviderKind.Gemini &&
                    m.Id.Contains("argon", StringComparison.OrdinalIgnoreCase)) ?? latest[0];
            Draft = Draft with { Model = preferred.Id, ReasoningEffort = preferred.Capabilities.PreferredEffort() };
            UpdateCapabilities();
            if (owner.Draft.Id is { } conversation) _ = SaveOutgoingOptionsAsync(conversation, Draft);
        }, error =>
        {
            if (disposed) return;
            if (error is not null && CurrentRequest())
            {
                var cached = modelCatalogues.GetValueOrDefault(binding) ?? new ModelCatalogue([]);
                modelCatalogues[binding] = cached with
                {
                    Error = error switch
                    {
                        OperationCanceledException => "模型目录读取超时，可点击刷新重试。",
                        PlaygroundProviderException provider => provider.Failure.Message + " 可点击刷新重试。",
                        _ => "模型目录未能读取；可刷新重试或手动填写 ID。"
                    }
                };
            }
            SyncModelCatalogue();
            CurrentPicker?.Populate();
            UpdateActions();
        }, lifetime.Token);
    }
}
