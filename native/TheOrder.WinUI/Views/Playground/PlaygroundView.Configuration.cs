using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using TheOrder.Application.Playground;

namespace TheOrder.WinUI.Views;

public sealed partial class PlaygroundView
{
    private bool contextConfirmation;

    private void ConnectSettings()
    {
        currentModel.Click += async (_, _) => await RunAsync(ShowModelPickerAsync);
        chatGptManage.Click += async (_, _) => await Windows.System.Launcher
            .LaunchUriAsync(new Uri(ChatGptSignInPolicy.Usage));
        systemPrompt.Click += async (_, _) => await RunAsync(ShowSystemPromptAsync);

        effort.OptionsSource = new[] { "低", "中", "高" };
        effort.OptionChanged += async (_, _) =>
        {
            if (!synchronizing && effort.OptionIndex >= 0)
            {
                Draft = Draft with { ReasoningEffort = EffortOptions[effort.OptionIndex] };
                await RunAsync(ApplyOptionsAsync);
            }
        };
        searchMode.Toggled += async (_, _) =>
        {
            if (!synchronizing)
            {
                Draft = Draft with { Search = searchMode.IsOn ? PlaygroundSearchMode.Smart : PlaygroundSearchMode.Off };
                await RunAsync(ApplyOptionsAsync);
            }
        };
        spoilerMode.Toggled += async (_, _) =>
        {
            if (!synchronizing)
            {
                Draft = Draft with
                {
                    Spoiler = spoilerMode.IsOn ? PlaygroundSpoilerMode.LibraryStatus : PlaygroundSpoilerMode.Full
                };
                await RunAsync(ApplyOptionsAsync);
            }
        };
        savedContext.Checked += async (_, _) =>
        {
            if (synchronizing || contextConfirmation) return;
            var owner = CaptureOptionsOwner();
            if (Current?.Temporary == true)
            {
                contextConfirmation = true;
                try
                {
                    if (await DialogAsync("使用已授权记录？", Label("仅为这段临时会话使用已授权的本地记录；临时消息不会进入长期历史和偏好记忆。", 14),
                        "本会话使用") != ContentDialogResult.Primary)
                    {
                        if (IsCurrentOptionsOwner(owner))
                        {
                            bool previous = synchronizing;
                            synchronizing = true;
                            savedContext.IsChecked = false;
                            synchronizing = previous;
                        }
                        return;
                    }
                }
                finally
                {
                    contextConfirmation = false;
                }
            }
            if (!IsCurrentOptionsOwner(owner)) return;
            var options = owner.Draft.Options with { UseSavedContext = true };
            owner.Draft.Options = options;
            await RunAsync(() => SaveOptionsAsync(owner.Draft.Id, options));
        };
        savedContext.Unchecked += async (_, _) =>
        {
            if (!synchronizing)
            {
                Draft = Draft with { UseSavedContext = false };
                await RunAsync(ApplyOptionsAsync);
            }
        };

        BindBudgetSlider("最大输出", "tokens", generationOutput);
        BindBudgetSlider("上下文", "字符", generationContext);
        BindBudgetSlider("等待上限", "秒", generationTimeout);
        generationSave.Click += async (_, _) => await RunAsync(SaveGenerationSettingsAsync);
    }

    private static Border Divider() => new() { Style = PlaygroundAppearance.Style("PGDivider") };

    private void SyncOptions()
    {
        var options = Draft;
        if (options.Spoiler != PlaygroundSpoilerMode.Full && options.Spoiler != PlaygroundSpoilerMode.LibraryStatus ||
            options.Search == PlaygroundSearchMode.Deep)
            Draft = options = options with
            {
                Spoiler = options.Spoiler == PlaygroundSpoilerMode.Full
                    ? PlaygroundSpoilerMode.Full
                    : PlaygroundSpoilerMode.LibraryStatus,
                Search = options.Search == PlaygroundSearchMode.Off
                    ? PlaygroundSearchMode.Off
                    : PlaygroundSearchMode.Smart
            };
        bool previous = synchronizing;
        synchronizing = true;
        try
        {
            searchMode.IsOn = options.Search != PlaygroundSearchMode.Off;
            spoilerMode.IsOn = options.Spoiler != PlaygroundSpoilerMode.Full;
            savedContext.IsChecked = options.UseSavedContext;
            SyncModelCatalogue();
            systemPromptPreview.Text = string.IsNullOrWhiteSpace(options.SystemInstructions)
                ? "设定 AI 的角色、语气和交流方式"
                : options.SystemInstructions;
        }
        finally
        {
            synchronizing = previous;
        }
        UpdateCapabilities();
    }

    private static readonly ImmutableArray<string> EffortOptions = ["low", "medium", "high"];

    private void UpdateCapabilities()
    {
        PlaygroundCapabilities capabilities;
        try
        {
            capabilities = service.Capabilities(Draft.Provider, Draft.Endpoint, Draft.Model);
        }
        catch
        {
            capabilities = new();
        }
        bool old = synchronizing;
        synchronizing = true;
        try
        {
            string? selectedEffort = capabilities.PreferredEffort(EffortOptions.Contains(Draft.ReasoningEffort ?? "")
                ? Draft.ReasoningEffort
                : null)
                ?? EffortOptions.FirstOrDefault(capabilities.SupportsEffort);
            if (Draft.ReasoningEffort != selectedEffort)
                Draft = Draft with { ReasoningEffort = selectedEffort };
            effort.OptionIndex = EffortOptions.IndexOf(selectedEffort ?? "");
            effort.PlaceholderText = "模型默认";
            effort.IsEnabled = selectedEffort is not null;
            effort.Visibility = Visibility.Visible;
        }
        finally
        {
            synchronizing = old;
        }
        ToolTipService.SetToolTip(effort, capabilities.Notice ?? (effort.IsEnabled
            ? "调节本模型的思考投入；应用于后续消息。"
            : "当前模型的思考等级尚未核实，使用服务商默认值。"));
        ToolTipService.SetToolTip(generationContext, "字符预算包含当前问题、历史、指令和工具资料。"
            + (capabilities.ContextTokens is { } input ? $" 此模型目录报告的输入上限为 {input:N0} token。" : ""));
        ToolTipService.SetToolTip(generationOutput, capabilities.MaximumOutputTokens is { } output
            ? $"此模型目录报告的输出上限为 {output:N0} token，发送时取它与此处设置的较小值。"
            : Draft.Provider == PlaygroundProviderKind.ChatGPT
                ? "ChatGPT 额度连接由服务端决定输出上限。"
                : "请求使用此处设置的输出上限，实际可用容量由模型决定。");
    }

    private void UpdateConnectionStatus()
    {
        bool chatGpt = Draft.Provider == PlaygroundProviderKind.ChatGPT;
        chatGptBadge.Visibility = chatGpt ? Visibility.Visible : Visibility.Collapsed;
        openAiUsage.Text = chatGpt ? "使用 ChatGPT 额度" : "按 OpenAI API 计费";
        bool showUsage = PlaygroundEndpointPolicy.Group(Draft.Provider) == PlaygroundProviderKind.OpenAI
            && CredentialAvailable
            && PlaygroundAuthorizationPolicy.CanSend(service.Snapshot.Settings);
        openAiUsage.Visibility = showUsage ? Visibility.Visible : Visibility.Collapsed;
        chatGptAccountLabel.Text = chatGptLabel ?? "";
        chatGptAccountLabel.Visibility = chatGptLabel is null ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(chatGptAccountLabel, chatGptLabel);
        generationOutput.Visibility = chatGpt ? Visibility.Collapsed : Visibility.Visible;
        savedContext.IsEnabled = service.Snapshot.Settings.Permissions.Library ||
            service.Snapshot.Settings.Permissions.History || service.Snapshot.Settings.Permissions.Memory;
    }

    private async Task ShowMemoriesAsync()
    {
        var query = new TextBox { PlaceholderText = "搜索记忆", MaxLength = 200 };
        var list = new ListView
        {
            MaxHeight = 180,
            SelectionMode = ListViewSelectionMode.Single,
            DisplayMemberPath = "Text"
        };
        var text = new TextBox
        {
            Header = "偏好内容",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 80,
            MaxHeight = 150,
            MaxLength = 2000,
            IsEnabled = false
        };
        var original = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, IsTextSelectionEnabled = true };
        var disabled = new CheckBox { Content = "暂不使用这条记忆", IsEnabled = false };
        var status = Label("选择一条记忆查看来源。", 12);
        var save = new Button { Content = "保存修改", IsEnabled = false };
        var forget = new Button { Content = "忘记这条偏好", IsEnabled = false };
        var source = new Button { Content = "查看原始讨论", IsEnabled = false };
        PlaygroundMemory? current = null;
        bool sync = false, confirmForget = false, memoryOpen = true;
        int memorySearchGeneration = 0;
        var memorySearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        async Task PopulateAsync()
        {
            string term = query.Text.Trim();
            int generation = ++memorySearchGeneration;
            PlaygroundMemory[] found;
            try
            {
                found = string.IsNullOrWhiteSpace(term) ? service.Snapshot.Memories
                    .OrderByDescending(x => x.UpdatedAt).Take(200).ToArray()
                               : await Task.Run(() => service.SearchMemories(term).ToArray(), lifetime.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                if (!disposed && memoryOpen && generation == memorySearchGeneration)
                    status.Text = "记忆搜索未能完成，可以重试。";
                return;
            }
            if (!memoryOpen || disposed || generation != memorySearchGeneration || query.Text.Trim() != term)
                return;
            var id = current?.Id;
            sync = true;
            list.ItemsSource = found;
            list.SelectedItem = id is { } value ? found.FirstOrDefault(x => x.Id == value) : null;
            sync = false;
            Select();
        }
        void Select()
        {
            if (sync) return;
            current = list.SelectedItem as PlaygroundMemory;
            sync = true;
            text.Text = current?.Text ?? "";
            disabled.IsChecked = current?.Disabled ?? false;
            text.IsEnabled = disabled.IsEnabled = save.IsEnabled = forget.IsEnabled = source.IsEnabled =
                current is not null;
            original.Text = current is null ? "" : (current.Kind == "inferred"
                ? "系统推测"
                : "用户观点") + " · " + current.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                + (string.IsNullOrWhiteSpace(current.OriginalQuote) ? "" : "\n来源原文：“" + current.OriginalQuote + "”");
            status.Text = current is null ? "当前没有可显示的记忆。" : "更改影响后续读取；已发送给服务商的信息无法撤回。";
            confirmForget = false;
            forget.Content = "忘记这条偏好";
            sync = false;
        }
        query.TextChanged += (_, _) =>
        {
            memorySearchGeneration++;
            memorySearchTimer.Stop();
            memorySearchTimer.Start();
        };
        list.SelectionChanged += (_, _) => Select();
        memorySearchTimer.Tick += async (_, _) =>
        {
            memorySearchTimer.Stop();
            await PopulateAsync();
        };
        disabled.Click += async (_, _) =>
        {
            if (current is null || sync) return;
            await RunAsync(async () =>
            {
                await service.SetMemoryDisabledAsync(current.Id, disabled.IsChecked == true, lifetime.Token);
                await PopulateAsync();
            });
        };
        save.Click += async (_, _) =>
        {
            if (current is null || string.IsNullOrWhiteSpace(text.Text)) return;
            await RunAsync(async () =>
            {
                await service.EditMemoryAsync(current.Id, text.Text.Trim(), lifetime.Token);
                status.Text = "已保存。新的明确表达优先于旧推测。";
                await PopulateAsync();
            });
        };
        forget.Click += async (_, _) =>
        {
            if (current is null) return;
            if (!confirmForget)
            {
                confirmForget = true;
                forget.Content = "确认忘记";
                status.Text = "将移除这条派生偏好并抑制从保留原话自动重新提取；原会话不会因此删除。";
                return;
            }
            await RunAsync(async () =>
            {
                await service.ForgetMemoryAsync(current.Id, lifetime.Token);
                current = null;
                await PopulateAsync();
            });
        };
        var actions = new TagFlowPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        actions.Children.Add(save);
        actions.Children.Add(disabled);
        actions.Children.Add(forget);
        actions.Children.Add(source);
        var content = new StackPanel
        {
            Spacing = 10,
            MinWidth = 280,
            MaxWidth = 620,
            Children = { query, list, text, original, actions, status }
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "偏好记忆",
            Content = new ScrollViewer
            {
                Content = content,
                MaxHeight = Math.Max(220, Math.Min(610, (XamlRoot?.Size.Height ?? 760) - 180)),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            },
            CloseButtonText = "关闭",
            RequestedTheme = PaletteTheme,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        PlaygroundAppearance.Scope(dialog);
        dialog.Style = PlaygroundAppearance.Style("PGDialog");
        dialog.CloseButtonStyle = PlaygroundAppearance.Style("PGGhostButton");
        StyleContent(content);
        dialog.Resources["ContentDialogMaxWidth"] = 760d;
        source.Click += async (_, _) =>
        {
            if (current is null) return;
            var origin = current;
            dialog.Hide();
            await OpenSourceAsync(new(origin.Id.ToString("N"), PlaygroundSourceKind.Memory, "记忆来源")
            {
                TargetId = origin.ConversationId.ToString(),
                MessageId = origin.MessageId.ToString(),
                WorkKey = origin.WorkKey,
                At = origin.CreatedAt
            });
        };
        await PopulateAsync();
        try
        {
            await dialog.ShowInShellAsync();
        }
        finally
        {
            memoryOpen = false;
            memorySearchGeneration++;
            memorySearchTimer.Stop();
        }
    }

    private static string Host(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        ? uri.Authority
        : "所选端点";

    private static int Number(double value, int fallback, int minimum, int maximum) => double.IsFinite(value)
        ? Math.Clamp((int)value, minimum, maximum)
        : fallback;

    private async Task ShowSystemPromptAsync()
    {
        var owner = CaptureOptionsOwner();
        var editor = new TextBox
        {
            Text = owner.Draft.Options.SystemInstructions,
            MaxLength = 8000,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 220,
            MaxHeight = Math.Max(220, Math.Min(480, (XamlRoot?.Size.Height ?? 760) - 300)),
            PlaceholderText = "例如：像熟悉视觉小说的朋友一样交流，语气自然直接，回答简洁；避免反复概括我的偏好。"
        };
        AutomationProperties.SetName(editor, "编辑对话预设");
        var body = new StackPanel { MinWidth = 280, MaxWidth = 620, Children = { editor } };
        if (await DialogAsync("对话预设", body, "保存") != ContentDialogResult.Primary || !IsCurrentOptionsOwner(owner))
            return;
        var options = owner.Draft.Options with { SystemInstructions = editor.Text.Trim() };
        owner.Draft.Options = options;
        SyncOptions();
        await SaveOptionsAsync(owner.Draft.Id, options);
    }
}
