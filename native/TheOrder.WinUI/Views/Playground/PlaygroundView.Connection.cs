using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using TheOrder.Application.Playground;

namespace TheOrder.WinUI.Views;

public sealed partial class PlaygroundView
{
    private static readonly PlaygroundProviderKind[] ProviderGroups = [.. PlaygroundEndpointPolicy.Services
        .Select(s => s.Kind)];
    private static readonly string[] OpenAiMethods = ["ChatGPT 登录", "API Key"];

    private static string ProviderName(PlaygroundProviderKind kind) =>
        PlaygroundEndpointPolicy.Find(kind)?.Name ?? kind.ToString();

    private static PlaygroundProviderKind OpenAiMethodFor(PlaygroundConversationOptions options,
        PlaygroundSettings settings)
    {
        if (options.Provider == PlaygroundProviderKind.ChatGPT) return options.Provider;
        if (options.Provider == PlaygroundProviderKind.OpenAI && (!string.IsNullOrWhiteSpace(options.Model)
            || settings.Connections.Any(c => c.Provider == PlaygroundProviderKind.OpenAI)))
            return options.Provider;
        return settings.Connections.FirstOrDefault(c =>
            PlaygroundEndpointPolicy.Group(c.Provider) == PlaygroundProviderKind.OpenAI)?.Provider
            ?? PlaygroundProviderKind.ChatGPT;
    }

    private static RadioButtons OpenAiMethodPicker(PlaygroundProviderKind provider, string automationId)
    {
        var picker = new RadioButtons
        {
            ItemsSource = OpenAiMethods,
            MaxColumns = 2,
            SelectedIndex = provider == PlaygroundProviderKind.OpenAI ? 1 : 0
        };
        AutomationProperties.SetName(picker, "OpenAI 连接方式");
        AutomationProperties.SetAutomationId(picker, automationId);
        return picker;
    }

    private static PlaygroundProviderKind SelectedOpenAiMethod(RadioButtons picker) =>
        picker.SelectedIndex == 1 ? PlaygroundProviderKind.OpenAI : PlaygroundProviderKind.ChatGPT;

    private Task ShowConnectionAsync() => ShowConnectionForProviderAsync(null);

    private async Task ShowConnectionForProviderAsync(PlaygroundProviderKind? preferred)
    {
        var owner = CaptureOptionsOwner();
        ChatGptAccountInfo? welcome = null;
        try
        {
            using var editor = new ConnectionEditor(this, owner.Draft.Options, preferred);
            if (!await editor.ShowAsync()) return;

            // Authorizations are global. Only the conversation that opened this dialog may switch models.
            var active = await editor.SaveAsync();
            if (active is not null && IsCurrentOptionsOwner(owner))
            {
                Draft = owner.Draft.Options.WithConnection(active);
                await ApplyOptionsAsync();
                if (active.Provider == PlaygroundProviderKind.ChatGPT) welcome = editor.ChatGpt.PendingWelcome;
            }
            SyncOptions();
        }
        finally
        {
            InvalidateModelCatalogues();
            await RefreshCredentialAsync();
            if (!disposed && welcome is { } account && await DialogAsync("正在使用 ChatGPT 额度",
                Label("此连接的对话将使用你授权的 ChatGPT 额度。你可以在 ChatGPT 用量设置中查看使用情况和调整额度。", 14),
                "知道了", dialog => dialog.CloseButtonText = "") == ContentDialogResult.Primary)
                await chatGptAccounts!.MarkWelcomedAsync(account.ClientId, lifetime.Token);
        }
    }

    // Unsaved keys belong to this dialog, never to a conversation, history or settings snapshot.
    private sealed class ConnectionEditor : IDisposable
    {
        private sealed class KeyDraft(PlaygroundConnection connection)
        {
            public PlaygroundConnection Connection { get; } = connection;
            public string Secret { get; set; } = "";
            public bool Remove { get; set; }
        }

        private readonly PlaygroundView view;
        private readonly PlaygroundConversationOptions original;
        private readonly Dictionary<PlaygroundProviderKind, KeyDraft> edits;
        private readonly SelectedFirstComboBox provider = new() { Header = "服务商", HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly RadioButtons openAiMethod;
        private readonly PasswordBox key = new() { Header = "API Key", MaxLength = 4096 };
        private readonly TextBlock endpoint = Label("", 12);
        private readonly TextBlock billing = Label("此方式按 OpenAI API 用量计费。", 12);
        private readonly Button clear = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly StackPanel keyPanel;
        private readonly CheckBox allow = new() { Content = "允许发送我主动提交的讨论内容" };
        private readonly CheckBox library = new() { Content = "按需读取本地游玩记录、状态、评分和评价（只读）" };
        private readonly CheckBox history = new() { Content = "检索本资料库的历史对话" };
        private readonly CheckBox memory = new() { Content = "使用已保存的偏好记忆" };
        private readonly CheckBox automatic = new() { Content = "自动整理有证据的文娱偏好" };
        private PlaygroundProviderKind current;
        private int checkGeneration;
        private bool closed;
        public ChatGptConnectionEditor ChatGpt { get; }

        public ConnectionEditor(PlaygroundView view, PlaygroundConversationOptions original,
            PlaygroundProviderKind? preferred)
        {
            this.view = view;
            this.original = original;
            var settings = view.service.Snapshot.Settings;
            edits = Enum.GetValues<PlaygroundProviderKind>()
                .ToDictionary(kind => kind, kind => new KeyDraft(settings.ConnectionFor(kind)));
            var group = PlaygroundEndpointPolicy.Group(preferred ?? original.Provider);
            var method = group == PlaygroundProviderKind.OpenAI && preferred.HasValue
                ? preferred.Value
                : OpenAiMethodFor(original, settings);
            current = group == PlaygroundProviderKind.OpenAI ? method : group;
            provider.OptionsSource = ProviderGroups.Select(ProviderName).ToArray();
            provider.OptionIndex = Array.IndexOf(ProviderGroups, group);
            openAiMethod = OpenAiMethodPicker(method, "PlaygroundOpenAiMethod");
            ChatGpt = new(view, original.ChatGptAccountId ?? edits[PlaygroundProviderKind.ChatGPT].Connection.ChatGptAccountId);
            allow.IsChecked = PlaygroundAuthorizationPolicy.CanSend(settings);
            library.IsChecked = settings.Permissions.Library;
            history.IsChecked = settings.Permissions.History;
            memory.IsChecked = settings.Permissions.Memory;
            automatic.IsChecked = settings.Permissions.AutoMemory;

            AutomationProperties.SetAutomationId(key, "PlaygroundApiKey");
            AutomationProperties.SetAutomationId(provider, "PlaygroundCredentialProvider");
            endpoint.Style = billing.Style = PlaygroundAppearance.Style("PGMetadataTextStyle");
            keyPanel = new StackPanel
            {
                Spacing = 8,
                Children = { billing, key, endpoint, clear }
            };
            provider.OptionChanged += async (_, _) => await ShowProviderAsync();
            openAiMethod.SelectionChanged += async (_, _) =>
            {
                if (openAiMethod.SelectedIndex >= 0 && provider.OptionIndex >= 0 &&
                    ProviderGroups[provider.OptionIndex] == PlaygroundProviderKind.OpenAI)
                    await ShowProviderAsync();
            };
            clear.Click += (_, _) =>
            {
                edits[current].Remove = true;
                key.Password = "";
                clear.Content = "保存时移除 Key";
                clear.IsEnabled = false;
            };
        }

        public async Task<bool> ShowAsync()
        {
            var connection = new StackPanel
            {
                Spacing = 12,
                Children = { provider, openAiMethod, ChatGpt.Panel, keyPanel }
            };
            var permissions = new StackPanel
            {
                Spacing = 10,
                Children = { ShellDialog.DialogHeading("全局授权"), allow, library, history, memory, automatic }
            };
            var panel = ResponsiveGrid.FieldRow(connection, ShellDialog.DialogSection(permissions), 274);
            panel.Width = Math.Clamp((view.XamlRoot?.Size.Width ?? 760) - 128, 280, 680);
            await ShowProviderAsync();
            var scroll = new ScrollViewer
            {
                Content = panel,
                MaxHeight = Math.Clamp((view.XamlRoot?.Size.Height ?? 760) - 220, 180, 620),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var result = await view.DialogAsync("连接与授权", scroll, "保存", dialog =>
            {
                ChatGpt.BusyChanged = busy =>
                    dialog.IsPrimaryButtonEnabled = provider.IsEnabled = openAiMethod.IsEnabled = !busy;
            });
            return result == ContentDialogResult.Primary;
        }

        private void CapturePassword()
        {
            if (current != PlaygroundProviderKind.ChatGPT)
                edits[current].Secret = key.Password;
        }

        private async Task ShowProviderAsync()
        {
            if (closed || ChatGpt.Busy || provider.OptionIndex < 0) return;
            CapturePassword();
            var group = ProviderGroups[provider.OptionIndex];
            bool openAi = group == PlaygroundProviderKind.OpenAI;
            current = openAi ? SelectedOpenAiMethod(openAiMethod) : group;
            var edit = edits[current];
            int check = ++checkGeneration;
            bool account = current == PlaygroundProviderKind.ChatGPT;
            openAiMethod.Visibility = openAi ? Visibility.Visible : Visibility.Collapsed;
            ChatGpt.Panel.Visibility = account ? Visibility.Visible : Visibility.Collapsed;
            keyPanel.Visibility = account ? Visibility.Collapsed : Visibility.Visible;
            billing.Visibility = current == PlaygroundProviderKind.OpenAI ? Visibility.Visible : Visibility.Collapsed;
            key.Password = edit.Secret;
            key.PlaceholderText = "输入此服务商的 API Key";
            clear.Content = edit.Remove ? "保存时移除 Key" : "移除此连接的本机 Key";
            clear.IsEnabled = false;
            endpoint.Text = Host(edit.Connection.Endpoint);
            if (account)
            {
                await ChatGpt.Reload();
                return;
            }

            try
            {
                bool exists = await view.service.HasCredentialAsync(current, edit.Connection.Endpoint, view.lifetime.Token);
                if (closed || check != checkGeneration) return;
                clear.IsEnabled = exists && !edit.Remove;
                if (clear.IsEnabled) key.PlaceholderText = "已保存；留空保留现有 Key";
            }
            catch (OperationCanceledException) { }
            catch
            {
                if (!closed && check == checkGeneration)
                    endpoint.Text = Host(edit.Connection.Endpoint) + " · 凭据状态暂不可读";
            }
        }

        public async Task<PlaygroundConnection?> SaveAsync()
        {
            CapturePassword();
            key.Password = "";
            var connections = view.service.Snapshot.Settings.Connections.ToList();
            await SaveKeysAsync(connections);
            var active = await SelectOpenAiAsync(connections);
            if (active is not null)
            {
                // New conversations use the first connection by default.
                connections.Remove(active);
                connections.Insert(0, active);
            }
            bool consent = allow.IsChecked == true;
            var next = view.service.Snapshot.Settings with
            {
                Enabled = true,
                DiscussionConsent = consent,
                Permissions = new(library.IsChecked == true, history.IsChecked == true,
                    memory.IsChecked == true, automatic.IsChecked == true),
                Connections = connections.Select(c => c with { Consented = consent }).ToImmutableArray()
            };
            await view.service.ConfigureAsync(next, view.lifetime.Token);
            return active;
        }

        private async Task SaveKeysAsync(List<PlaygroundConnection> connections)
        {
            foreach (var (kind, edit) in edits)
            {
                if (kind == PlaygroundProviderKind.ChatGPT) continue;
                bool replace = !string.IsNullOrWhiteSpace(edit.Secret);
                if (!replace && !edit.Remove) continue;
                string address = PlaygroundEndpointPolicy.Normalize(kind, edit.Connection.Endpoint);
                if (replace)
                    await view.service.SaveCredentialAsync(kind, address, edit.Secret, view.lifetime.Token);
                else
                    await view.service.ClearCredentialAsync(kind, address, view.lifetime.Token);

                if (!connections.Any(c => c.Matches(kind, address)))
                    connections.Add(new(kind, address, kind == original.Provider ? original.Model : edit.Connection.Model));
            }
        }

        private async Task<PlaygroundConnection?> SelectOpenAiAsync(List<PlaygroundConnection> connections)
        {
            if (ChatGpt.SelectedId is { } accountId)
            {
                const PlaygroundProviderKind kind = PlaygroundProviderKind.ChatGPT;
                int index = connections.FindIndex(c => c.Provider == kind);
                if (index < 0)
                    connections.Add(new(kind, PlaygroundEndpointPolicy.Default(kind)) { ChatGptAccountId = accountId });
                else if (connections[index].ChatGptAccountId != accountId)
                    connections[index] = connections[index] with { ChatGptAccountId = accountId, Model = "" };

                if (current == kind) return connections.First(c => c.Provider == kind);
            }
            if (current != PlaygroundProviderKind.OpenAI) return null;

            var api = edits[current].Connection;
            if (await view.service.HasCredentialAsync(current, api.Endpoint, view.lifetime.Token))
                return connections.FirstOrDefault(c => c.Provider == current) ?? new(current, api.Endpoint, api.Model);
            if (original.Provider != current) view.ShowError("保存 API Key 后即可切换到 OpenAI API。");
            return null;
        }

        public void Dispose()
        {
            closed = true;
            key.Password = "";
            foreach (var edit in edits.Values) edit.Secret = "";
            ChatGpt.Dispose();
        }
    }
}
