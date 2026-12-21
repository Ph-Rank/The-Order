using System.Text;
using static TheOrder.Application.Playground.PlaygroundText;

namespace TheOrder.Application.Playground;

// Created once per admitted send or retry. The service keeps the writer and
// the revocation gate. Tools see only this scoped view and return data as text.
internal sealed partial class PlaygroundTurn(PlaygroundService owner, PlaygroundIdentity identity,
    PlaygroundConversation conversation, PlaygroundSettings settings, long generation, Guid turnId, Guid? retryId,
    string question, ImmutableArray<PlaygroundAttachment> attachments, CancellationToken cancellation,
    CancellationToken timeout, PlaygroundSubmission submission) : IDisposable
{
    private static readonly PlaygroundPermissions NoContext = new();
    private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout);
    private PlaygroundState? admittedState;
    private MessageAdmission? admission;
    private bool libraryCaptured;

    internal PlaygroundConversation Conversation { get; } = conversation;
    internal PlaygroundConversationOptions Options => Conversation.Options;
    internal PlaygroundSettings Settings { get; } = settings;
    internal long Generation { get; } = generation;
    internal PlaygroundSubmission Submission { get; } = submission;
    internal Guid UserId { get; } = retryId ?? Guid.NewGuid();
    internal Guid AssistantId { get; } = Guid.NewGuid();
    internal Guid Id { get; } = turnId;
    internal string Question { get; } = question;
    internal ImmutableArray<PlaygroundAttachment> Attachments { get; } = attachments;
    internal CancellationToken Token => stop.Token;
    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PlaygroundState Snapshot => owner.Snapshot;
    internal DateTimeOffset Now => owner.Clock();
    internal PlaygroundActiveSession? ActiveSession => owner.ReadSession();
    internal IPlaygroundProvider Provider => owner.Provider(Options.Provider);
    internal PlaygroundCapabilities Capabilities => Provider.Capabilities(Options.Model, Options.Endpoint);
    internal int MaximumReplyCharacters => (int)Math.Min(1048576L, (long)Settings.MaximumOutputTokens * 16);

    internal bool SavedContext => Options.UseSavedContext;
    internal PlaygroundPermissions Permissions
    {
        get
        {
            EnsureCurrent();
            if (!SavedContext) return NoContext;
            var grants = Settings.Permissions;
            return grants.AutoMemory && (!grants.Memory || Conversation.Temporary)
                ? grants with { AutoMemory = false }
                : grants;
        }
    }

    // Grounding evidence is restricted to this turn and a single library snapshot.
    internal LibrarySnapshot? LibrarySnapshot { get; private set; }
    internal StringBuilder Text { get; } = new();
    internal Dictionary<string, PlaygroundSource> Sources { get; } = new(StringComparer.Ordinal);
    internal HashSet<Guid> ContextMessageIds { get; } = [];
    internal List<PlaygroundMemory> Proposed { get; } = [];
    internal List<string> Activities { get; } = [];
    internal List<PlaygroundWireMessage> Context { get; } = [];

    // Only the owner may publish a continuation to another turn.
    internal PlaygroundContinuation? Continuation { get; set; }
    internal PlaygroundConversationTape? ConversationTape { get; set; }
    internal PlaygroundConversationTape? PendingTape { get; set; }
    internal ImmutableArray<Guid> TapeContextMessageIds { get; set; } = [];
    internal string ConversationBinding { get; set; } = "";
    internal PlaygroundActiveSession? TapeActivity { get; set; }

    internal PlaygroundUsage? Usage { get; private set; }
    internal PlaygroundCostEstimate? Cost { get; private set; }
    internal bool IncludesPlayData { get; set; }
    internal string? PlaytimeRankingStamp { get; set; }
    internal PlaygroundRetention Retention { get; set; }
    internal string? Suggestions { get; set; }
    internal string? GameTitle { get; set; }
    internal string? SafePublicQuestion { get; set; }
    internal PlaygroundMessageStatus? SearchCompletion { get; set; }
    internal Dictionary<(PlaygroundChargeKind, string), string?> Research { get; } = [];
    internal string Binding { get; } = string.Join(':', identity.ProfileId, identity.StoreId, generation,
        conversation.Id, turnId, conversation.Options.Provider,
        PlaygroundEndpointPolicy.Normalize(conversation.Options.Provider, conversation.Options.Endpoint),
        conversation.Options.Model, conversation.Options.ChatGptAccountId);

    internal void EnsureCurrent() => owner.EnsureCurrent(this);

    internal MessageAdmission AdmissionFor(PlaygroundState snapshot)
    {
        EnsureCurrent();
        if (!ReferenceEquals(admittedState, snapshot))
        {
            admission = new MessageAdmission(this, snapshot);
            admittedState = snapshot;
        }
        return admission!;
    }

    internal LibrarySnapshot? ReadLibrary()
    {
        if (!Permissions.Library) return null;
        if (!libraryCaptured)
        {
            var value = owner.ReadCurrentLibrary();
            EnsureCurrent();
            LibrarySnapshot = value;
            libraryCaptured = true;
        }
        return LibrarySnapshot;
    }

    internal bool LibraryCurrent()
    {
        if (!SavedContext || !Settings.Permissions.Library) return true;
        var current = owner.ReadCurrentLibrary();
        if (ReferenceEquals(current, LibrarySnapshot)) return true;
        if (PlaytimeRankingStamp is not null && PlaytimeRankingStamp != PlaygroundPlaytimeRanking.PlaytimeRankingIdentity(current))
            return false;
        return PlaytimeRankingStamp is not null &&
            Options.Provider != PlaygroundProviderKind.Gemini;
    }

    internal void Activity(string value)
    {
        EnsureCurrent();
        if (Activities.Count >= 24 || Activities.Contains(value)) return;
        Activities.Add(value);
        owner.Preview(this, false);
    }

    internal void DependOn(Guid id)
    {
        if (id == Guid.Empty || id == AssistantId) return;
        if (ContextMessageIds.Count >= 1024 && !ContextMessageIds.Contains(id))
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported, "本轮上下文依赖达到上限，请缩小问题后重试。"));
        ContextMessageIds.Add(id);
    }

    internal void LocalSource(PlaygroundSource source)
    {
        if (source.MessageId is { } text && Guid.TryParse(text, out var id)) DependOn(id);
        if (Sources.Count >= 64 && !Sources.ContainsKey(source.Id))
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported, "本轮资料来源已达到上限，请缩小问题后重试。"));
        Sources.TryAdd(source.Id, source);
    }

    internal void RegisterWeb(PlaygroundSource source)
    {
        if (Options.Search == PlaygroundSearchMode.Off) return;
        if (source.Kind != PlaygroundSourceKind.Web || !PlaygroundEndpointPolicy.SafePublicUrl(source.Url) || source.Id.Length is < 1 or > 160
            || !source.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            return;
        if (Sources.TryGetValue(source.Id, out var previous) && previous.Url != source.Url)
            return;
        if (Sources.Count >= 64 && !Sources.ContainsKey(source.Id)) return;
        Sources[source.Id] = source with
        {
            Title = Redacted(source.Title, 240),
            Quote = source.Quote is null ? null : Redacted(source.Quote, 1000)
        };
    }

    // A grounded-only reply cannot be combined with earlier draft text or replayed.
    internal void MakeDisplayOnly(PlaygroundResearchResult result)
    {
        Retention = result.Retention;
        Suggestions = result.SearchSuggestionsHtml;
        Continuation = null;
        ConversationTape = null;
        PendingTape = null;
        Proposed.Clear();
        Text.Clear();
        Sources.Clear();
        ContextMessageIds.Clear();
        owner.ClearPortablePreview(this);
    }

    internal void RecordCharge(PlaygroundUsage? usage, DateTimeOffset at, PlaygroundChargeKind kind)
    {
        var provider = Options.Provider;
        var model = Options.Model;
        if (!PlaygroundUsage.IsValid(usage))
        {
            var invalid = PlaygroundCostEstimate.Unknown("服务商用量结构无效，未推定为免费请求。");
            Cost = PlaygroundCostEstimate.Combine(Cost, invalid);
            return;
        }
        if (provider != PlaygroundProviderKind.Grok && usage?.ReportedCostUsd is not null)
            usage = usage with { ReportedCostUsd = null };
        Usage = PlaygroundUsage.Combine(Usage, usage);
        var charge = PlaygroundPricing.Calculate(provider, model, usage, at, kind);
        Cost = PlaygroundCostEstimate.Combine(Cost, charge);
    }

    public void Stop()
    {
        try
        {
            stop.Cancel();
        }
        catch (ObjectDisposedException) when (Finished.Task.IsCompleted) { /* Completed after the owner released its lock. */ }
    }

    public void Dispose() => stop.Dispose();
}
