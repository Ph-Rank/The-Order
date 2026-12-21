using static TheOrder.Application.Playground.PlaygroundText;
using static TheOrder.Application.Playground.PlaygroundValidation;

namespace TheOrder.Application.Playground;

// Start here. Send admits a single turn. Replies publishes its progress and
// outcome. Archive alone serializes writes. Continuity handles optional replay.
// Application-owned lifetime. Views only observe immutable snapshots; providers
// and tools never receive the profile store or a mutable library object.
public sealed partial class PlaygroundService : IAsyncDisposable
{
    private readonly IPlaygroundStore store;
    private readonly IPlaygroundCredentials credentials;
    private readonly Dictionary<PlaygroundProviderKind, IPlaygroundProvider> providers;
    internal readonly Func<LibrarySnapshot?> ReadCurrentLibrary;
    internal readonly Func<PlaygroundActiveSession?> ReadSession;
    internal readonly Func<DateTimeOffset> Clock;
    private readonly object gate = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private PlaygroundState state;
    private long generation;
    private bool initialized, closing, disposed, configurationUncertain;
    private PlaygroundTurn? active;
    public event Action<PlaygroundChange>? Changed;

    public PlaygroundState Snapshot { get { lock (gate) return state; } }

    public bool IsGenerating { get { lock (gate) return active is { } r && !r.Token.IsCancellationRequested; } }

    public Guid? ActiveConversationId { get { lock (gate) return active?.Conversation.Id; } }

    public PlaygroundService(IPlaygroundStore store, IPlaygroundCredentials credentials,
        IEnumerable<IPlaygroundProvider> providers,
        Func<LibrarySnapshot?> library, Func<PlaygroundActiveSession?>? activeSession = null,
        Func<DateTimeOffset>? clock = null)
    {
        this.store = store;
        this.credentials = credentials;
        this.providers = providers.ToDictionary(p => p.Kind);
        ReadCurrentLibrary = library;
        ReadSession = activeSession ?? (() => null);
        Clock = clock ?? (() => DateTimeOffset.UtcNow);
        state = new() { Identity = store.Identity };
    }

    public async Task<Guid> CreateConversationAsync(bool temporary = false,
        PlaygroundConversationOptions? template = null, CancellationToken cancellation = default)
    {
        await InitializeAsync(cancellation).ConfigureAwait(false);
        var id = Guid.NewGuid();
        var now = Clock();
        await Mutate(s =>
        {
            if (s.Conversations.Length >= 500)
                throw new InvalidOperationException("会话数量已达上限，请先整理现有会话。");
            // A model choice is reusable. An overlay belongs to one game's conversation only.
            var options = template ?? PlaygroundConversationOptions.DefaultFor(s.Settings);
            options = CheckedOptions(options with
            {
                GameOverlayKey = null,
                UseSavedContext = !temporary && options.UseSavedContext,
                WorkProgress = temporary ? ImmutableDictionary<string, string>.Empty : options.WorkProgress
            });
            return s with
            {
                Conversations = s.Conversations.Add(new(id, temporary ? "临时会话" : "新会话", now, now, options, temporary))
            };
        }, cancellation, !temporary).ConfigureAwait(false);
        Notify(id, null, "conversation");
        return id;
    }

    public Task RenameConversationAsync(Guid id, string title, CancellationToken cancellation = default)
    {
        title = title.Trim();
        if (title.Length is < 1 or > 120 || title.Any(char.IsControl))
            throw new ArgumentException("会话名称应为 1–120 个字符。");
        return ChangeConversation(id, c => c with { Title = title, UpdatedAt = Clock() }, cancellation);
    }

    private static PlaygroundConversationOptions CheckedOptions(PlaygroundConversationOptions options)
    {
        options = options with
        {
            Endpoint = PlaygroundEndpointPolicy.Normalize(options.Provider, options.Endpoint),
            Search = options.Search == PlaygroundSearchMode.Deep ? PlaygroundSearchMode.Smart : options.Search
        };
        Validate(options);
        return options;
    }

    public Task UpdateConversationAsync(Guid id, PlaygroundConversationOptions options,
        CancellationToken cancellation = default)
    {
        options = CheckedOptions(options);
        var current = Snapshot.Conversations.FirstOrDefault(c => c.Id == id);
        if (current is not null && (current.Options.UseSavedContext && !options.UseSavedContext ||
            current.Options.Spoiler != options.Spoiler
            || current.Options.Search != options.Search ||
            current.Options.SystemInstructions != options.SystemInstructions
            || current.Options.Provider != options.Provider ||
            current.Options.ChatGptAccountId != options.ChatGptAccountId
            || current.Options.WorkProgress.Count != options.WorkProgress.Count
            || current.Options.WorkProgress.Any(p => !options.WorkProgress.TryGetValue(p.Key, out var value) ||
                value != p.Value)))
            Invalidate();
        return ChangeConversation(id, c => c with { Options = options, UpdatedAt = Clock() }, cancellation);
    }

    private async Task ChangeConversation(Guid id, Func<PlaygroundConversation, PlaygroundConversation> change,
        CancellationToken cancellation)
    {
        await InitializeAsync(cancellation).ConfigureAwait(false);
        var temporary = Conversation(id).Temporary;
        await Mutate(s => s with
        {
            Conversations = s.Conversations.Select(c => c.Id == id ? change(c) : c).ToImmutableArray()
        }, cancellation, !temporary).ConfigureAwait(false);
        Notify(id, null, "conversation");
    }

    public async Task DeleteConversationAsync(Guid id, CancellationToken cancellation = default)
    {
        Invalidate();
        await InitializeAsync(cancellation).ConfigureAwait(false);
        var temporary = Conversation(id).Temporary;
        await Mutate(s =>
        {
            var removed = s.Messages.Where(m => m.ConversationId == id).Select(m => m.Id).ToHashSet();
            return s with
            {
                Conversations = s.Conversations.Where(c => c.Id != id).ToImmutableArray(),
                Messages = s.Messages.Where(m => m.ConversationId != id).ToImmutableArray(),
                Memories = s.Memories.Where(m => m.ConversationId != id && !removed.Contains(m.MessageId))
                    .ToImmutableArray(),
                Suppressions = s.Suppressions.Where(x => !x.MessageIds.All(removed.Contains)).ToImmutableArray()
            };
        }, cancellation, !temporary).ConfigureAwait(false);
        Notify(id, null, "deleted");
    }

    public async Task ConfigureAsync(PlaygroundSettings settings, CancellationToken cancellation = default)
    {
        settings = settings with
        {
            Connections = settings.Connections.Select(c => c with
            {
                Endpoint = PlaygroundEndpointPolicy.Normalize(c.Provider, c.Endpoint)
            }).ToImmutableArray()
        };
        Validate(settings);
        // Capture the user's revocation intent before waiting for a writer that
        // may already be publishing the last model response atomically.
        Invalidate();
        lock (gate) configurationUncertain = true;
        await InitializeAsync(cancellation).ConfigureAwait(false);
        // A failed revocation save pauses sending for this process. It must not
        // silently continue under the old disk grant after the user's intent.
        await Mutate(s => s with { Settings = settings }, cancellation).ConfigureAwait(false);
        lock (gate) configurationUncertain = false;
        Notify(null, null, "settings");
    }

    public IReadOnlyList<PlaygroundConversation> SearchConversations(string query)
    {
        var s = Snapshot;
        var score = ScoreFor([query]);
        var best = s.Conversations.Where(c => !c.Temporary).ToDictionary(c => c.Id, _ => 0d);
        foreach (var message in s.Messages)
            if (message.Retention == PlaygroundRetention.Portable &&
                best.TryGetValue(message.ConversationId, out double previous))
                best[message.ConversationId] = Math.Max(previous, score(message.Text));
        return s.Conversations.Where(c => !c.Temporary).Select(c => (Conversation: c,
            Score: score(c.Title) + best[c.Id]))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenByDescending(x => x.Conversation.UpdatedAt)
            .Take(100).Select(x => x.Conversation).ToArray();
    }

    public IReadOnlyList<PlaygroundMemory> SearchMemories(string query)
    {
        var score = ScoreFor([query]);
        return Snapshot.Memories.Where(m => score(m.Text) > 0).OrderByDescending(m => m.UpdatedAt).Take(200).ToArray();
    }

    public async Task EditMemoryAsync(Guid id, string text, CancellationToken cancellation = default)
    {
        text = text.Trim();
        if (text.Length is < 1 or > 2000) throw new ArgumentException("记忆内容应为 1–2000 个字符。");
        Invalidate();
        await Mutate(s => s with
        {
            Memories = s.Memories.Select(m => m.Id == id
                   ? m with
                   {
                       Text = text,
                       Kind = "user-edited",
                       UpdatedAt = Clock(),
                       SupersededBy = null
                   } : m).ToImmutableArray()
        }, cancellation).ConfigureAwait(false);
        Notify(null, null, "memory");
    }

    public async Task ForgetMemoryAsync(Guid id, CancellationToken cancellation = default)
    {
        Invalidate();
        await Mutate(s =>
               {
                   var memory = s.Memories.FirstOrDefault(m => m.Id == id) ?? throw new ArgumentException("记忆已不存在。");
                   var users = s.Messages.Where(m => m.Role == "user" && (m.Id == memory.MessageId ||
                       Normalize(m.Text).Contains(Normalize(memory.OriginalQuote ?? memory.Text),
                           StringComparison.Ordinal))).Select(m => m.Id).ToImmutableArray();
                   var direct = s.Messages.Where(m => m.Role == "assistant" &&
                       m.Sources.Any(x => x.TargetId == id.ToString("N"))).Select(m => m.Id);
                   var messages = MessageAdmission.SuppressedMessageIds(s, users.Concat(direct)).ToImmutableArray();
                   return s with
                   {
                       Memories = s.Memories.Where(m => m.Id != id && !messages.Contains(m.MessageId))
                           .ToImmutableArray(),
                       Suppressions = s.Suppressions.Add(new(Guid.NewGuid(), id,
                           Hash(memory.OriginalQuote ?? memory.Text), messages, Clock(), memory.WorkKey)),
                       Messages = s.Messages.Select(m => messages.Contains(m.Id) && m.Role == "assistant"
                           ? m with { Sources = [] }
                           : m).ToImmutableArray()
                   };
               }, cancellation).ConfigureAwait(false);
        Notify(null, null, "forgotten");
    }

    public async Task SetMemoryDisabledAsync(Guid id, bool disabled, CancellationToken cancellation = default)
    {
        Invalidate();
        await Mutate(s => s with
        {
            Memories = s.Memories.Select(m => m.Id == id ? m with
            {
                Disabled = disabled,
                UpdatedAt = Clock()
            } : m).ToImmutableArray()
        }, cancellation).ConfigureAwait(false);
        Notify(null, null, "memory");
    }

    public Task<bool> HasCredentialAsync(PlaygroundProviderKind provider, string endpoint,
        CancellationToken cancellation = default)
        => credentials.HasAsync(provider, PlaygroundEndpointPolicy.Normalize(provider, endpoint), cancellation);

    public async Task SaveCredentialAsync(PlaygroundProviderKind provider, string endpoint, string key,
        CancellationToken cancellation = default)
    {
        Invalidate();
        await credentials.SaveAsync(provider, PlaygroundEndpointPolicy.Normalize(provider, endpoint), key, cancellation).ConfigureAwait(false);
        Notify(null, null, "credentials");
    }

    public async Task ClearCredentialAsync(PlaygroundProviderKind provider, string endpoint,
        CancellationToken cancellation = default)
    {
        Invalidate();
        await credentials.ClearAsync(provider, PlaygroundEndpointPolicy.Normalize(provider, endpoint), cancellation).ConfigureAwait(false);
        Notify(null, null, "credentials");
    }

    public async Task<(int RawCount, ImmutableArray<PlaygroundModel> Models)> ListModelsAsync(
        PlaygroundModelSource source, CancellationToken cancellation = default, int limitSeconds = 30)
    {
        var s = Snapshot;
        var endpoint = PlaygroundEndpointPolicy.Normalize(source.Provider, source.Endpoint);
        if (!PlaygroundAuthorizationPolicy.CanSend(s.Settings))
            throw new InvalidOperationException("请先启用对话功能并确认全局讨论授权。");
        lock (gate)
            if (configurationUncertain) throw new InvalidOperationException("授权设置尚未安全保存，请先重新保存设置。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(limitSeconds, s.Settings.TimeoutSeconds)));
        try
        {
            var raw = await Provider(source.Provider).ListModelsAsync(endpoint, deadline.Token,
                source.Account).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return (raw.Length, PlaygroundModelSelection.SelectLatest(source.Provider, raw));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested &&
            deadline.IsCancellationRequested && s.Settings.TimeoutSeconds < limitSeconds)
        {
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Timeout, "模型列表读取超时；可手动重试，或直接填写模型 ID。"));
        }
    }

    public PlaygroundCapabilities Capabilities(PlaygroundProviderKind provider, string endpoint, string model)
        => Provider(provider).Capabilities(model, PlaygroundEndpointPolicy.Normalize(provider, endpoint));

    internal IPlaygroundProvider Provider(PlaygroundProviderKind kind) => providers.GetValueOrDefault(kind)
        ?? throw new InvalidOperationException("此服务商暂不可用。");

    private PlaygroundConversation Conversation(Guid id) => Snapshot.Conversations.FirstOrDefault(c => c.Id == id)
        ?? throw new ArgumentException("会话已不存在。");

    private void Notify(Guid? conversation, Guid? turn, string kind)
    {
        foreach (Action<PlaygroundChange> listener in Changed?.GetInvocationList() ?? [])
            try
            {
                listener(new(conversation, turn, kind));
            }
            catch { /* An observer cannot own the request lifecycle. */ }
    }

    private void ThrowClosed()
    {
        if (disposed || closing) throw new ObjectDisposedException(nameof(PlaygroundService));
    }

    private void Invalidate(Guid? conversation = null)
    {
        PlaygroundTurn? cancel;
        lock (gate)
        {
            if (conversation is not null && active?.Conversation.Id != conversation) return;
            generation++;
            nativeTape = null;
            cancel = active;
            if (cancel is not null) cancel.Continuation = null;
        }
        cancel?.Stop();
        if (cancel is not null) Notify(cancel.Conversation.Id, cancel.Id, "stopping");
    }

    public void Stop() { Invalidate(); }

    public async ValueTask DisposeAsync()
    {
        PlaygroundTurn? turn;
        lock (gate)
        {
            if (disposed || closing) return;
            closing = true;
            generation++;
            nativeTape = null;
            turn = active;
        }
        turn?.Stop();
        if (turn is not null)
            try
            {
                await turn.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
        lock (gate)
        {
            disposed = true;
            active = null;
        }
    }
}
