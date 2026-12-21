using System.Collections.Immutable;
using System.IO.MemoryMappedFiles;
using System.Text;
using TheOrder.Application.Playground;

namespace TheOrder.Platform.Windows;

// One launch-scoped projection of the SAME chat service and profile. Native
// renderers get text, public model labels and transient pixels, never API keys.
internal sealed partial class WindowsGameChat : IDisposable
{
    private readonly MemoryMappedFile mapping;
    internal readonly MemoryMappedViewAccessor View;
    private readonly Func<CancellationToken, Task<PlaygroundService>> factory;
    private readonly Func<bool> current;
    private readonly CancellationTokenSource lifetime;
    private readonly object gate = new();
    private readonly string key, title;
    private readonly Func<GameChatLine, GameChatLine>? format;
    private readonly MemoryStream projection = new();
    private readonly Dictionary<Guid, (PlaygroundMessage Message, byte[] Wire)> renderedLines = [];
    private PlaygroundService? service;
    private Guid conversation;
    private PlaygroundConversation? draft;

    private sealed record ModelChoice(PlaygroundModelSource Source, string Id, string Label);

    private readonly List<ModelChoice> models = [];
    private Task pending = Task.CompletedTask;
    private Task discovery = Task.CompletedTask;
    private CancellationTokenSource? turn;
    private bool wasBusy;
    private bool catalogDirty;
    private int catalogGeneration;
    private bool disposed, dirty = true, loading;
    private int sequence;
    private int request;
    private string status = "在主程序中配置连接后，即可在这里对话。";
    private (string Text, PlaygroundSubmission Submission)? awaitingInput;
    private long published;

    public WindowsGameChat(string name, string key, string title,
        Func<CancellationToken, Task<PlaygroundService>> factory,
        Func<bool> current, CancellationToken cancellation, Func<GameChatLine, GameChatLine>? format = null)
    {
        this.format = format;
        this.key = key;
        this.title = title;
        this.factory = factory;
        this.current = current;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        mapping = MemoryMappedFile.CreateNew(name + ".chat", GameChatWire.MaximumBytes,
            MemoryMappedFileAccess.ReadWrite);
        View = mapping.CreateViewAccessor();
        View.Write(ChatHeader.Magic, GameChatWire.Magic);
        View.Write(ChatHeader.Version, GameChatWire.Version);
        View.Write(ChatHeader.Owner, Environment.ProcessId);
        View.Write(ChatHeader.Capture, 1);
        Publish();
    }

    public void Bind(int pid, long created)
    {
        lock (gate)
        {
            if (disposed) return;
            View.Write(ChatHeader.Pid, pid);
            View.Write(ChatHeader.Created, created);
            View.Write(ChatHeader.Focus, 0);
            View.Write(ChatHeader.CaptureRequest, 0);
            View.Write(ChatHeader.CaptureAck, 0);
        }
    }

    public void Tick(bool visible)
    {
        lock (gate)
        {
            if (disposed) return;
            if (catalogDirty && service is not null && discovery.IsCompleted)
            {
                catalogDirty = false;
                discovery = DiscoverAsync(service);
            }
            if (visible && !loading && service is null)
            {
                loading = true;
                pending = OpenAsync();
            }
            if (!ProcessRequest()) return;
            bool busy = Busy;
            if (busy != wasBusy)
            {
                dirty = true;
                wasBusy = busy;
            }
            if (dirty && Environment.TickCount64 - published > 90) Publish();
        }
    }

    private bool Busy => !pending.IsCompleted ||
        (service?.ActiveConversationId == conversation && service.IsGenerating);

    // Read one complete command. A changed sequence means the writer has
    // already started another request. Retry on the next tick without acking.
    private bool ProcessRequest()
    {
        int next = View.ReadInt32(ChatHeader.Request);
        if (next == request) return true;
        var command = (ChatRequest)View.ReadInt32(ChatHeader.Command);
        int argument = View.ReadInt32(ChatHeader.Argument);
        string? text = ReadInput();
        if (View.ReadInt32(ChatHeader.Request) != next) return false;
        request = next;
        View.Write(ChatHeader.Ack, next);

        if (text is null) return true;
        switch (command)
        {
            case ChatRequest.Stop:
                turn?.Cancel();
                if (service?.ActiveConversationId == conversation) service.Stop();
                dirty = true;
                break;
            case ChatRequest.Send when pending.IsCompleted && text.Length > 0:
                pending = SendAsync(text);
                break;
            case ChatRequest.Model or ChatRequest.Effort or ChatRequest.Search or ChatRequest.Spoiler
                when pending.IsCompleted:
                pending = ChangeAsync(command, argument);
                break;
        }
        return true;
    }

    private static readonly UTF8Encoding InputEncoding = new(false, true);

    private string? ReadInput()
    {
        int length = View.ReadInt32(ChatHeader.InputLength);
        if (length is < 0 or >= GameChatWire.InputBytes) return null;
        if (length == 0) return "";
        var bytes = new byte[length];
        View.ReadArray(GameChatWire.Input, bytes, 0, length);
        try
        {
            return InputEncoding.GetString(bytes).Trim();
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private async Task OpenAsync()
    {
        try
        {
            var chat = await factory(lifetime.Token).ConfigureAwait(false);
            await chat.InitializeAsync(lifetime.Token).ConfigureAwait(false);
            Check();
            var snapshot = chat.Snapshot;
            lock (gate)
            {
                Check();
                service = chat;
                chat.Changed += Changed;
                var existing = snapshot.Conversations.FirstOrDefault(c => c.Options.GameOverlayKey == key);
                if (existing is null)
                {
                    var options = snapshot.Conversations
                        .Where(c => !c.Temporary && !string.IsNullOrWhiteSpace(c.Options.Model))
                        .OrderByDescending(c => c.UpdatedAt).FirstOrDefault()?.Options;
                    options ??= PlaygroundConversationOptions.DefaultFor(snapshot.Settings);
                    string caption = "游戏中 · " + string.Concat(title.Where(c => !char.IsControl(c)));
                    var now = DateTimeOffset.UtcNow;
                    draft = new(Guid.NewGuid(), MediaFields.Prefix(caption, 120), now, now,
                        options with { GameOverlayKey = key }, false);
                }
                conversation = existing?.Id ?? draft!.Id;
                status = "";
                discovery = DiscoverAsync(chat);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            status = "对话未就绪，请先在主程序中配置连接与授权。";
        }
        finally
        {
            lock (gate)
            {
                loading = false;
                dirty = true;
            }
        }
    }

    private async Task DiscoverAsync(PlaygroundService chat)
    {
        int generation;
        lock (gate) generation = catalogGeneration;
        try
        {
            foreach (var connection in chat.Snapshot.Settings.Connections)
            {
                Check();
                lock (gate)
                    if (generation != catalogGeneration) return;
                var source = connection.ModelSource;
                IEnumerable<ModelChoice> choices;
                try
                {
                    var catalogue = await chat.ListModelsAsync(source, lifetime.Token,
                        limitSeconds: 25).ConfigureAwait(false);
                    choices = catalogue.Models.Select(m => new ModelChoice(source, m.Id, m.Name));
                }
                catch (Exception e) when (e is not OutOfMemoryException && !lifetime.IsCancellationRequested)
                {
                    if (string.IsNullOrWhiteSpace(connection.Model)) continue;
                    choices = [new(source, connection.Model, connection.Model)];
                }
                lock (gate)
                {
                    if (disposed || generation != catalogGeneration) return;
                    foreach (var choice in choices)
                    {
                        int index = models.FindIndex(m => m.Source == source && m.Id == choice.Id);
                        if (index >= 0)
                            models[index] = choice;
                        else if (models.Count < GameChatWire.MaxModels) models.Add(choice);
                        dirty = true;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task SendAsync(string text)
    {
        turn?.Dispose();
        turn = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = turn.Token;
        try
        {
            Check();
            if (service is null || conversation == Guid.Empty) throw new InvalidOperationException();
            if (service.IsGenerating)
            {
                status = "另一段对话正在回复，请稍候。";
                return;
            }
            if (draft is not null && service.Snapshot.Conversations
                .FirstOrDefault(c => c.Options.GameOverlayKey == key) is { } existing)
            {
                conversation = existing.Id;
                draft = null;
            }
            var options = CurrentOptions(service) ?? throw new InvalidOperationException();
            if (string.IsNullOrWhiteSpace(options.Model))
            {
                status = "请先在主程序连接模型，然后在这里选择型号。";
                return;
            }
            bool image = View.ReadInt32(ChatHeader.Capture) != 0;
            ImmutableArray<PlaygroundAttachment> attachments = [];
            if (image)
            {
                if (!service.Capabilities(options.Provider, options.Endpoint, options.Model).ImageInput)
                {
                    status = "当前型号不支持图片，请更换模型或关闭读取画面。";
                    return;
                }
                status = "正在读取当前游戏画面…";
                Mark();
                attachments = [await CaptureAsync(token).ConfigureAwait(false)];
            }
            Check();
            status = "";
            Mark();
            token.ThrowIfCancellationRequested();
            var submission = new PlaygroundSubmission();
            lock (gate) awaitingInput = (text, submission);
            if (draft is { } newConversation)
            {
                await service.SendGameAsync(newConversation, text, attachments, token,
                    submission).ConfigureAwait(false);
                if (!submission.Accepted)
                    status = token.IsCancellationRequested ? "已停止。" : "首条消息未保存，可重新发送。";
            }
            else
                await service.SendAsync(conversation, text, attachments, token, submission).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            status = "已停止。";
        }
        catch (PlaygroundProviderException e)
        {
            status = e.Failure.Message;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            status = e is GameFrameUnavailableException ? "未能取得游戏画面；本轮尚未发送。可关闭读取画面后发送文字。" : "未能发送，请检查主程序中的连接、模型与授权。";
        }
        finally
        {
            lock (gate)
            {
                awaitingInput = null;
                dirty = true;
            }
        }
    }

    private async Task ChangeAsync(ChatRequest command, int argument)
    {
        try
        {
            Check();
            if (service is null || conversation == Guid.Empty || service.IsGenerating) return;
            var options = CurrentOptions(service) ?? throw new InvalidOperationException();
            if (command == ChatRequest.Model)
            {
                ModelChoice model;
                lock (gate)
                {
                    if (argument < 0 || argument >= models.Count) return;
                    model = models[argument];
                }
                var capabilities = service.Capabilities(model.Source.Provider, model.Source.Endpoint, model.Id);
                var effort = capabilities.PreferredEffort(options.ReasoningEffort) ??
                    capabilities.ReasoningEfforts.FirstOrDefault();
                options = options with
                {
                    Provider = model.Source.Provider,
                    Endpoint = model.Source.Endpoint,
                    Model = model.Id,
                    ReasoningEffort = effort,
                    ChatGptAccountId = model.Source.Account
                };
            }
            else if (command == ChatRequest.Effort)
                options = options with
                {
                    ReasoningEffort = argument switch { 0 => "low", 1 => "medium", _ => "high" }
                };
            else if (command == ChatRequest.Search)
                options = options with
                {
                    Search = argument == 0 ? PlaygroundSearchMode.Off : PlaygroundSearchMode.Smart
                };
            else if (command == ChatRequest.Spoiler)
                options = options with
                {
                    Spoiler = argument == 0 ? PlaygroundSpoilerMode.Full : PlaygroundSpoilerMode.LibraryStatus
                };
            if (draft is { } unsent)
                draft = unsent with { Options = options };
            else
                await service.UpdateConversationAsync(conversation, options, lifetime.Token).ConfigureAwait(false);
            status = "";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            status = "设置未能保存。";
        }
        finally
        {
            Mark();
        }
    }

    private PlaygroundConversationOptions? CurrentOptions(PlaygroundService? chat)
        => chat?.Snapshot.Conversations.FirstOrDefault(c => c.Id == conversation)?.Options ?? draft?.Options;

    private void Check()
    {
        lifetime.Token.ThrowIfCancellationRequested();
        if (!current()) throw new OperationCanceledException();
    }

    private void Changed(PlaygroundChange change)
    {
        lock (gate)
        {
            if (disposed || change.IsPreview && change.ConversationId != conversation) return;
            if (change.Kind is "settings" or "credentials")
            {
                catalogGeneration++;
                models.Clear();
                catalogDirty = true;
            }
            if (change.ConversationId == conversation && change.Kind == "started" &&
                awaitingInput is { Submission.Accepted: true } sent)
            {
                ClearAcceptedDraft(sent.Text);
                draft = null;
                awaitingInput = null;
            }
            dirty = true;
        }
    }

    // Only clear the text that the service accepted. Preserve edits typed
    // while a screenshot or first-message commit was still in progress.
    private void ClearAcceptedDraft(string text)
    {
        int length = View.ReadInt32(ChatHeader.DraftLength);
        if (length is < 0 or >= GameChatWire.InputBytes) return;
        var bytes = new byte[length];
        View.ReadArray(GameChatWire.Draft, bytes, 0, length);
        if (Encoding.UTF8.GetString(bytes).Trim() != text) return;
        View.Write(ChatHeader.DraftSequence, View.ReadInt32(ChatHeader.DraftSequence) + 1);
        View.Write(ChatHeader.DraftLength, 0);
        Thread.MemoryBarrier();
        View.Write(ChatHeader.DraftSequence, View.ReadInt32(ChatHeader.DraftSequence) + 1);
    }

    private void Mark() { lock (gate) dirty = true; }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            if (service is not null)
            {
                service.Changed -= Changed;
                if (service.ActiveConversationId == conversation) service.Stop();
            }
            View.Write(ChatHeader.Magic, 0);
        }
        _ = ReleaseAsync();
    }

    private async Task ReleaseAsync()
    {
        try
        {
            await Task.WhenAll(pending, discovery).ConfigureAwait(false);
        }
        catch { }
        lock (gate)
        {
            turn?.Dispose();
            projection.Dispose();
            View.Dispose();
            mapping.Dispose();
            lifetime.Dispose();
        }
    }
}
