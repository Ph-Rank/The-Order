using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TheOrder.Application.Playground;
using TheOrder.Presentation;
using Windows.System;

namespace TheOrder.WinUI.Views;

public sealed class PlaygroundConversationItem(PlaygroundConversation conversation) : INotifyPropertyChanged
{
    public PlaygroundConversation Conversation { get; private set; } = conversation;
    public Guid Id => Conversation.Id;
    public string Title => Conversation.Title;
    public string Summary => (Conversation.Temporary ? "临时 · " : "") + Conversation.UpdatedAt
        .ToLocalTime().ToString("MM-dd HH:mm");
    public string Tooltip => Title + "\n" + Summary;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(PlaygroundConversation value)
    {
        if (Conversation == value) return;
        Conversation = value;
        PropertyChanged?.Invoke(this, new(nameof(Title)));
        PropertyChanged?.Invoke(this, new(nameof(Summary)));
        PropertyChanged?.Invoke(this, new(nameof(Tooltip)));
    }
}

// The app owns the service lifetime. Navigating away disposes neither the
// service nor a request explicitly started by the user.
public sealed partial class PlaygroundView : UserControl, IDisposable
{
    private readonly PlaygroundService service;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ObservableCollection<PlaygroundConversationItem> conversationRows = [];
    private readonly PlaygroundTranscript transcript;

    internal Action<string, InfoBarSeverity>? ReportNotice { get; set; }
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

    private sealed class ConversationDraft(Guid? id, PlaygroundConversationOptions options)
    {
        public Guid? Id { get; } = id;
        public PlaygroundConversationOptions Options = options;
        public string Text = "";
        public ImmutableArray<AttachmentDraft> Files = [];
    }

    private readonly Dictionary<Guid, ConversationDraft> drafts = [];
    private readonly ConversationDraft unnamed = new(null, new());
    private ConversationDraft activeDraft;
    private bool? shownStop;
    private bool inputFocused;
    private ImmutableArray<PlaygroundConversation> lastConversations;
    private bool initialized, disposed, synchronizing, sending, fullRefreshPending;
    private int operations, refreshes, navigationGeneration, searchGeneration;
    private PendingTurn? pendingTurn;

    private sealed record PendingTurn(Guid ConversationId, PlaygroundScrollIntent? ScrollIntent,
        string? Text = null, ImmutableArray<AttachmentDraft> Files = default)
    {
        internal PlaygroundSubmission Submission { get; } = new();
    }

    private Task? initialize;
    private ElementTheme canonicalWindowTheme;

    internal ElementTheme PaletteTheme => canonicalWindowTheme is ElementTheme.Light or ElementTheme.Dark
        ? canonicalWindowTheme
        : ActualTheme;
    private bool themePaintQueued;
    private string lastPaintTheme = "none", lastPaintReason = "none", queuedPaintReason = "none";
    private readonly List<object> paintTrace = [];

    public Func<PlaygroundSource, Task>? OpenSource { get; set; }
    public Guid? SelectedConversationId => activeDraft.Id;

    public void FollowWindowTheme(ElementTheme theme)
    {
        if (theme is not (ElementTheme.Light or ElementTheme.Dark))
            throw new ArgumentOutOfRangeException(nameof(theme), "An actual window theme is required.");
        if (disposed) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => FollowWindowTheme(theme));
            return;
        }
        // The window owns the theme truth. A missed/early inherited theme event
        // must not leave C# brushes and native ThemeResources on opposite themes.
        canonicalWindowTheme = theme;
        if (RequestedTheme != theme) RequestedTheme = theme;
        PaintWorkspace("window-theme");
        QueueThemePaint("window-theme");
    }

    public PlaygroundView(PlaygroundService service, IChatGptAccounts? chatGptAccounts = null)
    {
        activeDraft = unnamed;
        this.service = service;
        this.chatGptAccounts = chatGptAccounts;
        PlaygroundAppearance.Scope(this);
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("ms-appx:///Views/PlaygroundTemplates.xaml")
        });
        InitializeComponent();
        transcript = new(messages, OpenSourceAsync, RetryAsync);
        ConnectPanels();
        ConnectSessions();
        ConnectReader();
        ConnectSettings();
        PlaygroundAppearance.Scope(sessions);
        PlaygroundAppearance.Scope(settingsScroll);
        ActualThemeChanged += (_, _) => QueueThemePaint("actual-theme");
        PaintWorkspace("construct");
        service.Changed += ServiceChanged;
        refreshTimer.Tick += (_, _) =>
        {
            refreshTimer.Stop();
            bool full = fullRefreshPending;
            fullRefreshPending = false;
            if (disposed || !initialized) return;
            // A stream changes only the already-published last reply. Never paint a
            // delayed delta into another draft, or skip a coalesced structural change.
            if (!full && service.Snapshot.Messages is [.., { Status: PlaygroundMessageStatus.Generating } reply]
                && transcript.UpdateReply(reply))
            {
                UpdateActions();
            }
            else Refresh();
        };
        searchTimer.Tick += async (_, _) =>
        {
            searchTimer.Stop();
            await SearchConversationsAsync();
        };
        Loaded += async (_, _) =>
        {
            QueueThemePaint("loaded");
            await InitializeAsync();
            QueueThemePaint("loaded-ready");
        };
        SizeChanged += (_, _) => ArrangeWorkspace();
        PlaygroundAppearance.PolicyChanged += AppearanceChanged;
    }

    public Task InitializeAsync() => initialize ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync(bool restoreLastGood = false)
    {
        retryInitialization.Visibility = restoreState.Visibility = Visibility.Collapsed;
        try
        {
            await service.InitializeAsync(lifetime.Token, restoreLastGood);
            if (disposed) return;
            initialized = true;
            unnamed.Options = PlaygroundConversationOptions.DefaultFor(service.Snapshot.Settings);
            SelectRecentDraft();
            Refresh(forceConversations: true, forceOptions: true);
            await RefreshCredentialAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            ShowError(!restoreLastGood ? "对话资料未能安全读取；原始资料已保留，不会自动重置。" : error switch
            {
                FileNotFoundException => "没有上一个有效版本可恢复。当前资料已保留，请保留该 Profile 并检查备份。",
                NotSupportedException => "较新或未知格式的 Playground 资料不能由此版本回退。",
                _ => "恢复未能完成；当前资料和已有备份均保留。请检查备份是否有效，不能降级覆盖较新格式。"
            });
            emptyTitle.Text = "对话资料需要恢复";
            emptyDescription.Text = "可以重试读取，或恢复上一份有效版本。";
            emptyDescription.Visibility = Visibility.Visible;
            empty.Visibility = Visibility.Visible;
            emptyConfigure.Visibility = Visibility.Collapsed;
            retryInitialization.Visibility = restoreState.Visibility = Visibility.Visible;
            settingsScroll.IsHitTestVisible = sessions.IsHitTestVisible = false;
            memoryButton.IsEnabled = conversationMenu.IsEnabled = composer.IsEnabled = false;
        }
    }

    private void ConnectSessions()
    {
        findConversation.Content = PlaygroundAppearance.Icon("\uE721");
        newConversation.Content = PlaygroundAppearance.IconLabel("\uE710", "新建会话", 14);
        newOptions.Content = PlaygroundAppearance.Icon("\uE712");
        connect.Content = PlaygroundAppearance.IconLabel("\uE8D7", "连接与授权", 13);
        memoryButton.Content = PlaygroundAppearance.Icon("\uE8EC");

        findConversation.Click += (_, _) =>
        {
            search.Visibility = search.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (search.Visibility == Visibility.Visible)
                search.Focus(FocusState.Programmatic);
            else
            {
                search.Text = "";
                RefreshConversations(true);
            }
        };
        newConversation.Click += async (_, _) => await RunAsync(() => CreateAsync(false));
        var newMenu = StyledMenu();
        var temporary = new MenuFlyoutItem { Text = "新建临时会话" };
        temporary.Click += async (_, _) => await RunAsync(() => CreateAsync(true));
        newMenu.Items.Add(temporary);
        newOptions.Flyout = newMenu;
        connect.Click += async (_, _) => await RunAsync(ShowConnectionAsync);
        memoryButton.Click += async (_, _) => await RunAsync(ShowMemoriesAsync);

        search.TextChanged += (_, _) =>
        {
            if (!synchronizing) RefreshConversations(true);
        };
        conversations.ItemsSource = conversationRows;
        conversations.SelectionChanged += async (_, _) =>
        {
            if (!synchronizing && conversations.SelectedItem is PlaygroundConversationItem item)
                await RunAsync(() => SelectAsync(item.Id));
        };
        conversations.ContainerContentChanging += (_, e) =>
        {
            if (!e.InRecycleQueue && e.Item is PlaygroundConversationItem item)
                e.ItemContainer.ContextFlyout = ConversationActions(item.Id);
        };
    }

    private void ConnectReader()
    {
        conversationMenu.Content = PlaygroundAppearance.Icon("\uE712");
        conversationMenu.Click += (_, _) =>
        {
            if (SelectedConversationId is { } id)
                ConversationActions(id).ShowAt(conversationMenu);
            else _ = RunAsync(() => CreateAsync(true));
        };
        goActive.Click += async (_, _) =>
        {
            if (service.ActiveConversationId is { } id) await RunAsync(() => SelectAsync(id));
        };
        emptyChatGpt.Click += async (_, _) =>
            await RunAsync(() => ShowConnectionForProviderAsync(PlaygroundProviderKind.ChatGPT));
        emptyConfigure.Click += async (_, _) => await RunAsync(ShowConnectionAsync);
        retryInitialization.Click += async (_, _) =>
        {
            initialize = null;
            await InitializeAsync();
        };
        restoreState.Click += async (_, _) => await RestoreAsync();
        attach.Content = PlaygroundAppearance.Icon("\uE723", 17);
        attach.Click += async (_, _) => await RunAsync(PickFilesAsync);
        send.Content = PlaygroundAppearance.Icon("\uE74A", 16);
        send.Click += async (_, _) =>
        {
            if (service.IsGenerating && service.ActiveConversationId == SelectedConversationId)
                service.Stop();
            else await SendAsync();
        };
        composer.TextChanged += (_, _) => UpdateActions();
        composer.GotFocus += (_, _) =>
        {
            inputFocused = true;
            PaintInputBorder();
        };
        composer.LostFocus += (_, _) =>
        {
            inputFocused = false;
            PaintInputBorder();
        };
        composer.KeyDown += async (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && Keyboard.IsDown(VirtualKey.Control))
            {
                e.Handled = true;
                await SendAsync();
            }
        };
    }

    private void QueueThemePaint(string reason)
    {
        if (disposed) return;
        queuedPaintReason = reason;
        if (themePaintQueued) return;
        themePaintQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            themePaintQueued = false;
            if (!disposed) PaintWorkspace("settled:" + queuedPaintReason);
        }))
            themePaintQueued = false;
    }

    private void PaintWorkspace(string reason = "direct")
    {
        lastPaintTheme = PaletteTheme.ToString();
        lastPaintReason = reason;
        Foreground = PlaygroundAppearance.Brush(this, "PGTextBrush");
        Background = layout.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        workbenchFrame.Background = PlaygroundAppearance.Brush(this, "PGCanvasBrush");
        workbenchFrame.BorderBrush = PlaygroundAppearance.Brush(this, "PGBorderBrush");
        sessionsHost.Background = sessions.Background = PlaygroundAppearance.Brush(this, "PGSidebarBrush");
        settingsHost.Background = settings.Background = PlaygroundAppearance.Brush(this, "PGPanelBrush");
        sessionSplit.PaneBackground = sessionsHost.Background;
        settingsSplit.PaneBackground = settingsHost.Background;
        inputSurface.Background = PlaygroundAppearance.Brush(this, "PGInputBrush");
        PaintInputBorder();
        modelSurface.Background = PlaygroundAppearance.Brush(this, "PGInputBrush");
        modelSurface.BorderBrush = PlaygroundAppearance.Brush(this, "PGBorderBrush");
        sessionsHost.BorderBrush = settingsHost.BorderBrush = PlaygroundAppearance.Brush(this, "PGBorderBrush");
        emptyDescription.Foreground = sessionNote.Foreground = PlaygroundAppearance.Brush(this, "PGSecondaryBrush");
        foreach (var element in VisualTree.Descendants(this))
        {
            if (element is PlaygroundMessageView message) message.RefreshTheme();
            if (element is PlaygroundMarkdownView markdown) markdown.RefreshTheme();
        }
        paintTrace.Add(new
        {
            reason,
            actualTheme = ActualTheme.ToString(),
            canonicalWindowTheme = canonicalWindowTheme.ToString(),
            requestedTheme = RequestedTheme.ToString(),
            palette = PaletteTheme.ToString(),
            highContrast = PlaygroundAppearance.HighContrast,
            canvas = PlaygroundAppearance.ColorOf(workbenchFrame.Background),
            foreground = PlaygroundAppearance.ColorOf(Foreground),
            input = PlaygroundAppearance.ColorOf(inputSurface.Background)
        });
        if (paintTrace.Count > 8) paintTrace.RemoveAt(0);
    }

    private void PaintInputBorder() => inputSurface.BorderBrush = PlaygroundAppearance.Brush(this, inputFocused
        ? "PGComposerFocusBrush"
        : "PGComposerBorderBrush");

    private void AppearanceChanged() => DispatcherQueue.TryEnqueue(() => QueueThemePaint("policy"));

    private MenuFlyout StyledMenu()
    {
        var style = new Style(typeof(MenuFlyoutPresenter))
        { BasedOn = (Style)Microsoft.UI.Xaml.Application.Current.Resources["OrderDropDownMenuStyle"] };
        style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, PlaygroundAppearance.ThemeFor(this)));
        return new MenuFlyout
        {
            MenuFlyoutPresenterStyle = style,
            ShouldConstrainToRootBounds = true,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight
        };
    }

    private void ServiceChanged(PlaygroundChange change)
    {
        if (disposed) return;
        int credentialEpoch = change.Kind == "credentials" ? Interlocked.Increment(ref modelCredentialEpoch) : 0;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (disposed) return;
            if (change.IsPreview && change.ConversationId != SelectedConversationId) return;
            fullRefreshPending |= !change.IsPreview;
            if (credentialEpoch > handledModelCredentialEpoch) InvalidateModelCatalogues();
            if (change.Kind == "settings") CurrentPicker?.Populate();
            if (!refreshTimer.IsEnabled) refreshTimer.Start();
        });
    }

    private void Refresh(bool forceConversations = false, bool forceOptions = false)
    {
        if (disposed || !initialized) return;
        refreshes++;
        var current = Current;
        bool replacedSelection = SelectedConversationId is not null && current is null;
        if (replacedSelection)
        {
            navigationGeneration++;
            InvalidateOptionsNavigation();
            SelectRecentDraft();
            current = Current;
            forceOptions = true;
        }
        bool selectionChanged = transcript.Select(SelectedConversationId);
        bool followAccepted = ConfirmAcceptedTurn();
        RenderDraftFiles();
        settingsScroll.IsHitTestVisible = sessions.IsHitTestVisible = true;
        memoryButton.IsEnabled = conversationMenu.IsEnabled = composer.IsEnabled = true;
        RefreshConversations(forceConversations);
        title.Text = current?.Title ?? "对话";
        ToolTipService.SetToolTip(title, current?.Title ?? "对话");
        sessionNote.Text = "临时会话 · 关闭后不保留";
        sessionNote.Visibility = current?.Temporary == true ? Visibility.Visible : Visibility.Collapsed;
        transcript.Refresh(service.Snapshot.Messages, followAccepted);
        bool isEmpty = transcript.Rows.Count == 0;
        empty.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (selectionChanged)
        {
            InteractionMotion.StopPage(isEmpty ? messages : empty);
            InteractionMotion.EnterPage(isEmpty ? empty : messages);
        }
        emptyTitle.Text = !CredentialAvailable ? "先连接你的模型服务商"
            : !PlaygroundAuthorizationPolicy.CanSend(service.Snapshot.Settings) ? "先完成发送授权" : "开始对话";
        emptyDescription.Visibility = Visibility.Collapsed;
        emptyConfigure.Visibility = !CredentialAvailable ||
            !PlaygroundAuthorizationPolicy.CanSend(service.Snapshot.Settings)
            ? Visibility.Visible
            : Visibility.Collapsed;
        emptyChatGpt.Visibility = chatGptAccounts is not null && !CredentialAvailable
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (forceOptions) SyncOptions();
        SyncGenerationSettings();
        UpdateConnectionStatus();
        UpdateActions();
        ArrangeWorkspace();
        if (replacedSelection) _ = RefreshCredentialAsync();
    }

    private void RefreshConversations(bool force = false)
    {
        if (!initialized || disposed) return;
        var array = service.Snapshot.Conversations;
        if (!force && array == lastConversations) return;
        lastConversations = array;
        // Temporary conversations remain reachable in this window, while the
        // service deliberately excludes them from the durable search index.
        searchGeneration++;
        searchTimer.Stop();
        if (!string.IsNullOrWhiteSpace(search.Text))
        {
            searchTimer.Start();
            return;
        }
        ApplyConversationRows(array.OrderByDescending(x => x.UpdatedAt).Take(100).ToArray());
    }

    private async Task SearchConversationsAsync()
    {
        if (!initialized || disposed || string.IsNullOrWhiteSpace(search.Text)) return;
        string query = search.Text.Trim();
        int generation = searchGeneration;
        try
        {
            var wanted = await Task.Run(() => service.SearchConversations(query).ToArray(), lifetime.Token);
            if (disposed || generation != searchGeneration || search.Text.Trim() != query) return;
            ApplyConversationRows(wanted);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!disposed && generation == searchGeneration) ShowError("会话搜索未能完成；原有会话仍保留，可以重试。");
        }
    }

    private void ApplyConversationRows(PlaygroundConversation[] wanted)
    {
        var ids = wanted.Select(x => x.Id).ToHashSet();
        synchronizing = true;
        try
        {
            for (int i = conversationRows.Count - 1; i >= 0; i--)
                if (!ids.Contains(conversationRows[i].Id)) conversationRows.RemoveAt(i);
            for (int i = 0; i < wanted.Length; i++)
            {
                int at = i;
                while (at < conversationRows.Count && conversationRows[at].Id != wanted[i].Id) at++;
                if (at == conversationRows.Count)
                    conversationRows.Insert(i, new(wanted[i]));
                else
                {
                    if (at != i) conversationRows.Move(at, i);
                    conversationRows[i].Update(wanted[i]);
                }
            }
            conversations.SelectedItem = conversationRows.FirstOrDefault(x => x.Id == SelectedConversationId);
        }
        finally
        {
            synchronizing = false;
        }
    }

    private PlaygroundConversation? Current => SelectedConversationId is { } id
        ? service.Snapshot.Conversations.FirstOrDefault(x => x.Id == id)
        : null;

    private PlaygroundConversationOptions Draft
    {
        get => activeDraft.Options;
        set => activeDraft.Options = value;
    }

    private ConversationDraft DraftFor(PlaygroundConversation c) => drafts.TryGetValue(c.Id, out var existing)
        ? existing : drafts[c.Id] = new(c.Id, c.Options);

    private void SelectRecentDraft()
    {
        var mostRecent = service.Snapshot.Conversations.MaxBy(c => c.UpdatedAt);
        activeDraft = mostRecent is null ? unnamed : DraftFor(mostRecent);
        composer.Text = activeDraft.Text;
    }

    private int LeaveConversation()
    {
        if (activeDraft.Id is not null) activeDraft.Text = composer.Text;
        SaveOutgoingOptions();
        InvalidateOptionsNavigation();
        return ++navigationGeneration;
    }

    private async Task<Guid?> CreateAsync(bool temporary, bool preserveComposer = false)
    {
        if (!initialized) return null;
        int navigation = LeaveConversation();
        var template = preserveComposer ? Draft : Draft with { UseSavedContext = !temporary };
        var id = await service.CreateConversationAsync(temporary, template, lifetime.Token);
        if (disposed || navigation != navigationGeneration ||
            service.Snapshot.Conversations.FirstOrDefault(c => c.Id == id) is not { } created)
            return null;
        activeDraft = DraftFor(created);
        if (preserveComposer)
            (activeDraft.Files, unnamed.Files) = (unnamed.Files, []);
        else composer.Text = "";
        search.Text = "";
        Refresh(forceConversations: true, forceOptions: true);
        await RefreshCredentialAsync();
        if (!disposed && navigation == navigationGeneration && SelectedConversationId == id)
            composer.Focus(FocusState.Programmatic);
        return !disposed && navigation == navigationGeneration && SelectedConversationId == id ? id : null;
    }

    private async Task SelectAsync(Guid id, bool showLatest = true)
    {
        if (SelectedConversationId == id)
        {
            if (!showLatest) transcript.Select(id, showLatest: false);
            return;
        }
        if (service.Snapshot.Conversations.FirstOrDefault(x => x.Id == id) is not { } target)
            return;
        int navigation = LeaveConversation();
        activeDraft = DraftFor(target);
        transcript.Select(id, showLatest);
        composer.Text = activeDraft.Text;
        Refresh(forceConversations: true, forceOptions: true);
        await RefreshCredentialAsync();
        if (!disposed && navigation == navigationGeneration && SelectedConversationId == id && showLatest)
            transcript.QueueFollowLatest();
    }

    private Task SendAsync() => RunTurnAsync(retry: null);

    private Task RetryAsync(Guid conversation) => RunTurnAsync(retry: conversation);

    // A new turn consumes a draft only on acceptance. A retry owns the same
    // generation slot and scroll intent but must never consume a draft.
    private async Task RunTurnAsync(Guid? retry)
    {
        if (disposed || service.IsGenerating || sending) return;
        if (retry is null && (!initialized || pickingAttachments ||
            string.IsNullOrWhiteSpace(composer.Text) && activeDraft.Files.IsEmpty))
            return;

        sending = true;
        UpdateActions();
        try
        {
            var intent = transcript.CaptureIntent();
            if (retry is { } id)
            {
                pendingTurn = new(id, intent);
                var pending = service.RetryAsync(id, submission: pendingTurn.Submission);
                Refresh();
                await pending;
            }
            else
                await SubmitDraftAsync(intent);
        }
        catch (OperationCanceledException) { }
        catch (PlaygroundProviderException error)
        {
            ShowError(error.Failure.Message);
        }
        catch
        {
            ShowError(retry is null
                ? "这轮讨论未能完成，请检查连接、模型和授权。已接收的内容保持原状。可手动重试。"
                : "重试未能完成；未自动重复发送，请检查配置后再试。");
        }
        finally
        {
            sending = false;
            if (pendingTurn?.Submission.Accepted != true) pendingTurn = null;
            if (!disposed) Refresh();
        }
    }

    private async Task SubmitDraftAsync(PlaygroundScrollIntent? scrollIntent)
    {
        if (!CredentialAvailable)
        {
            await ShowConnectionAsync();
            return;
        }
        string text = composer.Text;
        var options = Draft;
        var files = activeDraft.Files;
        if (string.IsNullOrWhiteSpace(options.Model))
        {
            ShowError("请先选择或填写模型 ID；输入内容已保留。");
            return;
        }
        if (!PlaygroundAuthorizationPolicy.CanSend(service.Snapshot.Settings))
        {
            ShowError("请先在左侧“连接与授权”中启用全局发送授权；输入内容已保留。");
            return;
        }
        if (SelectedConversationId is null && await CreateAsync(false, preserveComposer: true) is null)
            return;
        var current = Current ?? throw new InvalidOperationException();
        await SaveOptionsAsync(current.Id, options);
        if (scrollIntent?.ConversationId != current.Id)
            scrollIntent = transcript.CaptureIntent();
        pendingTurn = new(current.Id, scrollIntent, text, files);
        var pending = service.SendAsync(current.Id, text, files.Select(x => x.Snapshot).ToImmutableArray(),
            submission: pendingTurn.Submission);
        Refresh();
        await pending;
    }

    private bool ConfirmAcceptedTurn()
    {
        if (pendingTurn is not { Submission.Accepted: true } pending) return false;
        pendingTurn = null;
        // Clear only after the service accepted the message. Late admission must
        // never erase new typing or the draft of a different conversation.
        bool follow = pending.ScrollIntent is { } intent && intent.ConversationId == pending.ConversationId &&
            transcript.AcceptTurn(intent);
        if (pending.Text is null) return follow; // Retry has no composer draft.
        if (SelectedConversationId == pending.ConversationId && composer.Text == pending.Text)
            composer.Text = "";
        if (!drafts.TryGetValue(pending.ConversationId, out var draft)) return follow;
        if (draft.Text == pending.Text) draft.Text = "";
        if (!pending.Files.IsEmpty) draft.Files = draft.Files.RemoveRange(pending.Files);
        return follow;
    }

    private void UpdateActions()
    {
        if (disposed) return;
        var selected = SelectedConversationId;
        bool own = selected.HasValue && service.IsGenerating && service.ActiveConversationId == selected;
        if (shownStop != own)
        {
            shownStop = own;
            send.Content = PlaygroundAppearance.Icon(own ? "\uE71A" : "\uE74A", 16);
            ToolTipService.SetToolTip(send, own ? "停止回复" : "发送消息");
        }
        AutomationProperties.SetName(send, own ? "停止当前回复" : "发送消息");
        send.IsEnabled = initialized && (own || operations == 0 && !sending && !pickingAttachments &&
            !service.IsGenerating && (!string.IsNullOrWhiteSpace(composer.Text) || !activeDraft.Files.IsEmpty));
        attach.IsEnabled = initialized && pickAttachments is not null && !pickingAttachments && operations == 0;
        generationSave.IsEnabled = initialized && generationDirty && !service.IsGenerating && operations == 0;
        foreach (var control in new[] { generationOutput, generationContext, generationTimeout })
            control.IsEnabled = initialized && !service.IsGenerating && operations == 0;
        bool other = service.IsGenerating && !own;
        goActive.Visibility = other ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(send, SendHelpText(own, other));
    }

    private string SendHelpText(bool own, bool other)
    {
        if (other) return "另一会话正在回复；本 Profile 同时只运行一轮。";
        if (own)
        {
            var reply = service.Snapshot.NewestFirst(SelectedConversationId.GetValueOrDefault())
                .FirstOrDefault(x => x.Status == PlaygroundMessageStatus.Generating);
            return reply?.Activities.LastOrDefault() ?? "正在回复…";
        }

        if (!CredentialAvailable)
            return Draft.Provider == PlaygroundProviderKind.ChatGPT
                ? "请登录 ChatGPT 并授权使用额度。"
                : "尚未配置此服务商的 API Key。";
        if (!PlaygroundAuthorizationPolicy.CanSend(service.Snapshot.Settings)) return "尚未授予全局发送授权。";
        return Draft.Search == PlaygroundSearchMode.Off ? "联网搜索已关闭；对话仍由所选服务商 API 处理。" : "";
    }

    private async Task OpenSourceAsync(PlaygroundSource source)
    {
        if (source.Kind == PlaygroundSourceKind.Attachment)
        {
            if (Guid.TryParse(source.MessageId, out var messageId) && int.TryParse(source.TargetId, out int index)
                && service.Snapshot.Messages.FirstOrDefault(x => x.Id == messageId) is { } message &&
                index >= 0 && index < message.Attachments.Length)
            {
                await PlaygroundAttachmentPreview.ShowAsync(XamlRoot, PaletteTheme, message.Attachments[index]);
                return;
            }
            ShowError("这份附件快照已不存在，原文件不会被重新打开。");
            return;
        }
        if (source.Kind is PlaygroundSourceKind.ChatMessage or PlaygroundSourceKind.Memory)
        {
            Guid? conversation = Guid.TryParse(source.TargetId, out var target) &&
                service.Snapshot.Conversations.Any(x => x.Id == target)
                ? target
                : null;
            Guid? message = Guid.TryParse(source.MessageId, out var origin) ? origin : null;
            if (conversation is null && message is { } originMessageId)
                conversation = service.Snapshot.Messages.FirstOrDefault(x => x.Id == originMessageId)?.ConversationId;
            if (conversation is null && source.Kind == PlaygroundSourceKind.Memory &&
                Guid.TryParse(source.TargetId ?? source.Id, out var memoryId))
                conversation = service.Snapshot.Memories.FirstOrDefault(x => x.Id == memoryId)?.ConversationId;
            if (conversation is { } found)
            {
                await SelectAsync(found, showLatest: false);
                if (disposed || SelectedConversationId != found) return;
                if (message is { } selectedMessageId) transcript.ShowMessage(selectedMessageId);
                return;
            }
            ShowError("原始讨论已删除或当前不可读取，这条来源不会跳到其他 Profile。");
            return;
        }
        if (OpenSource is not null)
        {
            await OpenSource(source);
            return;
        }
        if (source.Kind == PlaygroundSourceKind.Web && PlaygroundMarkdownView.Allowed(source.Url))
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri(source.Url!));
            return;
        }
        ShowError("此来源的位置暂时不可用；原始记录没有更改。");
    }

    private MenuFlyout ConversationActions(Guid id)
    {
        var menu = StyledMenu();
        var rename = new MenuFlyoutItem { Text = "重命名" };
        var delete = new MenuFlyoutItem { Text = "删除会话" };
        rename.Click += async (_, _) => await RunAsync(() => RenameAsync(id));
        delete.Click += async (_, _) => await RunAsync(() => DeleteAsync(id));
        var createTemporary = new MenuFlyoutItem { Text = "新建临时会话" };
        createTemporary.Click += async (_, _) => await RunAsync(() => CreateAsync(true));
        menu.Items.Add(rename);
        menu.Items.Add(delete);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(createTemporary);
        return menu;
    }

    private async Task RenameAsync(Guid id)
    {
        var conversation = service.Snapshot.Conversations.FirstOrDefault(x => x.Id == id);
        if (conversation is null) return;
        var name = new TextBox { Text = conversation.Title, Header = "会话名称", MaxLength = 120, MinWidth = 280 };
        if (await DialogAsync("重命名会话", name, "保存") == ContentDialogResult.Primary &&
            !string.IsNullOrWhiteSpace(name.Text))
            await service.RenameConversationAsync(id, name.Text.Trim(), lifetime.Token);
        Refresh(forceConversations: true);
    }

    private async Task DeleteAsync(Guid id)
    {
        var content = new TextBlock
        {
            Text = "会话及其派生记忆、摘要和检索记录会从本机移除。已发送给服务商的信息及已有导出副本无法由此撤回。",
            MaxWidth = 460,
            TextWrapping = TextWrapping.Wrap
        };
        if (await DialogAsync("删除这段会话？", content, "删除") != ContentDialogResult.Primary) return;
        await service.DeleteConversationAsync(id, lifetime.Token);
        drafts.Remove(id);
        Refresh(forceConversations: true, forceOptions: true);
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (disposed) return;
        operations++;
        UpdateActions();
        try
        {
            await operation();
        }
        catch (OperationCanceledException) { }
        catch (PlaygroundProviderException error)
        {
            ShowError(error.Failure.Message);
        }
        catch
        {
            ShowError("操作未能完成，请检查所选内容与配置后重试。原有资料保持不变。");
        }
        finally
        {
            operations--;
            if (!disposed)
            {
                Refresh();
                UpdateActions();
            }
        }
    }

    private async Task RestoreAsync()
    {
        if (initialized) return;
        if (await DialogAsync("恢复上一份有效资料？", Label("会保留当前密文副本，再恢复同一 Profile 的上一个有效版本。较新格式不能降级覆盖；没有有效备份时不会自动新建空资料。", 14),
            "保留当前并恢复") != ContentDialogResult.Primary)
            return;
        if (!disposed) await (initialize = InitializeCoreAsync(restoreLastGood: true));
    }

    private void ShowError(string message)
    {
        if (!disposed) ReportNotice?.Invoke(message, InfoBarSeverity.Warning);
    }

    private async Task<ContentDialogResult> DialogAsync(string heading, object content, string primary = "保存",
        Action<ContentDialog>? configure = null)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = heading,
            Content = content,
            PrimaryButtonText = primary,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.None,
            RequestedTheme = PaletteTheme,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        PlaygroundAppearance.Scope(dialog);
        dialog.Style = PlaygroundAppearance.Style("PGDialog");
        dialog.PrimaryButtonStyle = PlaygroundAppearance.Style("PGDialogPrimaryAction");
        dialog.CloseButtonStyle = PlaygroundAppearance.Style("PGDialogAction");
        StyleContent(content);
        dialog.Resources["ContentDialogMaxWidth"] = 760d;
        configure?.Invoke(dialog);
        return await dialog.ShowInShellAsync();
    }

    private Brush Brush(string key) => PlaygroundAppearance.Brush(this, key switch
    {
        "TextSecondaryBrush" => "PGSecondaryBrush",
        "DividerBrush" => "PGBorderBrush",
        _ => key
    });

    private static void StyleContent(object? value)
    {
        if (value is SelectedFirstComboBox) return;
        if (value is TextBox text)
            PlaygroundAppearance.Apply(text, "PGTextBox");
        else if (value is PasswordBox password)
            PlaygroundAppearance.Apply(password, "PGPasswordBox");
        else if (value is NumberBox number)
            PlaygroundAppearance.Apply(number, "PGNumberBox");
        else if (value is Button button)
            PlaygroundAppearance.Apply(button, "PGButton");
        else if (value is CheckBox check)
            PlaygroundAppearance.Apply(check, "PGCheckBox");
        else if (value is ListView list)
            list.ItemContainerStyle = PlaygroundAppearance.Style("PGListViewItem");
        if (value is Panel panel)
            foreach (var child in panel.Children) StyleContent(child);
        else if (value is ContentControl content)
            StyleContent(content.Content);
        else if (value is Border border)
            StyleContent(border.Child);
        else if (value is ScrollViewer scroll) StyleContent(scroll.Content);
    }

    private static TextBlock Label(string text, double size = 13) => new()
    {
        Text = text,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap
    };

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        InvalidateOptionsNavigation();
        service.Changed -= ServiceChanged;
        PlaygroundAppearance.PolicyChanged -= AppearanceChanged;
        refreshTimer.Stop();
        searchTimer.Stop();
        searchGeneration++;
        transcript.Dispose();
        lifetime.Cancel();
        lifetime.Dispose();
        DisposePanels();
        foreach (var view in VisualTree.Descendants(this).OfType<PlaygroundMessageView>())
            view.Dispose();
    }
}
