using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using TheOrder.Application.Playground;

namespace TheOrder.Platform.Windows;

// Profile-owned sidecar. It never opens another library writer or changes its schema.
public sealed class WindowsPlaygroundStore : IPlaygroundStore
{
    private readonly PlaygroundDisk disk;
    // Serialized by PlaygroundDisk. Only reuse a sanitized, immutable snapshot
    // after verifying the *entire* current file under this Windows user.
    private (byte[] Hash, PlaygroundState Value)? published;

    public PlaygroundIdentity Identity => disk.Identity;

    public WindowsPlaygroundStore(NativeConfiguration configuration) => disk = new(configuration);

    public async Task<PlaygroundState?> LoadAsync(CancellationToken cancellation)
    {
        return await disk.WithDirectory(false, folder => Task.FromResult(folder is null
            ? null
            : ReadCurrent(folder)), cancellation).ConfigureAwait(false);
    }

    public async Task SaveAsync(PlaygroundState state, long expectedRevision, CancellationToken cancellation)
    {
        await disk.WithDirectory(true, async folder =>
        {
            var prior = ReadCurrent(folder!, saving: true);
            if ((prior?.Revision ?? 0) != expectedRevision || state.Revision != expectedRevision + 1)
                throw new InvalidOperationException("Playground 资料已变化，请重新读取后再保存。");
            var clean = PersistentProjection(state);
            var index = clean.ValidateArchive(Identity);
            var cipher = Encode(clean, cancellation, out var hash);
            try
            {
                // Cancellation before the atomic commit; once begun, finish consistently.
                cancellation.ThrowIfCancellationRequested();
                if (prior is not null)
                {
                    // A recovery point may roll back content, never privacy decisions.
                    var recovery = RecoveryProjection(prior, clean, index);
                    recovery.ValidateArchive(Identity);
                    var backup = Encode(recovery, default, out _);
                    try
                    {
                        await WindowsAtomicFile.WriteAsync(Path.Combine(folder!, "state-v1.lastgood.dpapi"),
                            backup).ConfigureAwait(false);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(backup);
                    }
                }
                await WindowsAtomicFile.WriteAsync(Path.Combine(folder!, "state-v1.dpapi"),
                    cipher).ConfigureAwait(false);
                published = (hash, clean);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(cipher);
            }
            return true;
        }, cancellation).ConfigureAwait(false);
    }

    private static byte[] Encode(PlaygroundState state, CancellationToken cancellation, out byte[] hash)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, PlaygroundDisk.Json);
        try
        {
            if (bytes.Length > PlaygroundDisk.MaximumBytes)
                throw new InvalidDataException("Playground 资料超过容量限制，请先整理对话。");
            cancellation.ThrowIfCancellationRequested();
            hash = SHA256.HashData(bytes);
            return WindowsDataProtection.Protect(bytes, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public async Task RestoreLastGoodAsync(CancellationToken cancellation)
    {
        await disk.WithDirectory(false, async folder =>
        {
            if (folder is null ||
                PlaygroundDisk.ReadBytes(Path.Combine(folder, "state-v1.lastgood.dpapi")) is not { } backup)
                throw new FileNotFoundException("没有可恢复的 Playground 备份。");
            Decode(backup);
            published = null;
            // Never downgrade a readable future format. Unknown/corrupt bytes are preserved.
            var current = PlaygroundDisk.ReadBytes(Path.Combine(folder, "state-v1.dpapi"), allowEmpty: true);
            if (current is not null)
            {
                try
                {
                    var plain = WindowsDataProtection.Protect(current, false);
                    try
                    {
                        using var document = JsonDocument.Parse(plain);
                        string[] known = ["Version", "Identity", "Revision", "Settings", "Conversations",
                            "Messages", "Memories", "Suppressions"];
                        if (document.RootElement.ValueKind != JsonValueKind.Object
                            || document.RootElement.TryGetProperty("Version", out var version) &&
                                version.GetInt32() != 1
                            || document.RootElement.EnumerateObject()
                                .Any(p => !known.Contains(p.Name, StringComparer.Ordinal)))
                            throw new NotSupportedException("较新或未知格式的 Playground 资料不能由此版本回退。");
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(plain);
                    }
                }
                catch (Exception error) when (error is CryptographicException or JsonException) { }
                var preserved = Path.Combine(folder, "state-preserved-" + Guid.NewGuid().ToString("N") + ".dpapi");
                await WindowsAtomicFile.WriteAsync(preserved, current).ConfigureAwait(false);
            }
            cancellation.ThrowIfCancellationRequested();
            await WindowsAtomicFile.WriteAsync(Path.Combine(folder, "state-v1.dpapi"), backup).ConfigureAwait(false);
            return true;
        }, cancellation).ConfigureAwait(false);
    }

    private PlaygroundState? ReadCurrent(string folder, bool saving = false)
    {
        var encrypted = PlaygroundDisk.ReadBytes(Path.Combine(folder, "state-v1.dpapi"));
        if (encrypted is not null) return Decode(encrypted, saving);
        try
        {
            using var backup = WindowsFilesystemIdentity.OpenChecked(Path.Combine(folder, "state-v1.lastgood.dpapi"));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        throw new InvalidDataException("对话主文件缺失，已保留上一次备份。请使用恢复功能。");
    }

    private PlaygroundState Decode(byte[] encrypted, bool saving = false)
    {
        try
        {
            var bytes = WindowsDataProtection.Protect(encrypted, false);
            try
            {
                if (saving && published is { } previous && SHA256.HashData(bytes).AsSpan().SequenceEqual(previous.Hash))
                    return previous.Value;
                var state = JsonSerializer.Deserialize<PlaygroundState>(bytes, PlaygroundDisk.Json) ??
                    throw new InvalidDataException("Playground 资料为空。");
                state.ValidateArchive(Identity);
                return state;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Playground 资料格式无法安全读取，原文件已保留。");
        }
        catch (CryptographicException)
        {
            throw new InvalidDataException("Playground 资料无法在当前 Windows 用户下解密，原文件已保留。");
        }
    }

    public static PlaygroundState PersistentProjection(PlaygroundState state)
    {
        var clean = state.WithoutTransientContent("该公开检索答复仅在当次会话中展示，未长期保存；可以重新检索。");
        if (clean.Memories.IsEmpty) return clean;
        var users = clean.Messages.Where(m => m.Role == "user").Select(m => m.Id).ToHashSet();
        return clean with { Memories = clean.Memories.Where(m => users.Contains(m.MessageId)).ToImmutableArray() };
    }

    private static PlaygroundState RecoveryProjection(PlaygroundState prior, PlaygroundState current,
        Dictionary<Guid, PlaygroundMessage> currentMessages)
    {
        var currentConversations = current.Conversations.ToDictionary(c => c.Id);
        var conversations = prior.Conversations.Where(c => currentConversations.ContainsKey(c.Id))
            .Select(c => c with { Options = currentConversations[c.Id].Options }).ToImmutableArray();
        var ids = conversations.Select(c => c.Id).ToHashSet();
        var messages = ImmutableArray.CreateBuilder<PlaygroundMessage>(prior.Messages.Length);
        foreach (var m in prior.Messages)
        {
            if (!ids.Contains(m.ConversationId) || !currentMessages.TryGetValue(m.Id, out var saved))
                continue;
            if (ReferenceEquals(saved, m))
            {
                messages.Add(m);
                continue;
            }
            bool complete = saved.Status == PlaygroundMessageStatus.Complete;
            messages.Add(m with
            {
                Sources = m.Sources.IsEmpty ? [] : m.Sources.Where(saved.Sources.Contains).ToImmutableArray(),
                Attachments = saved.Attachments,
                Usage = saved.Usage,
                Cost = saved.Cost,
                Status = complete ? m.Status : saved.Status,
                Text = complete ? m.Text : saved.Text,
                Error = complete ? m.Error : saved.Error
            });
        }
        var users = messages.Where(m => m.Role == "user").Select(m => m.Id).ToHashSet();
        return prior with
        {
            Settings = current.Settings,
            Conversations = conversations,
            Messages = messages.DrainToImmutable(),
            Memories = current.Memories.Where(m => ids.Contains(m.ConversationId) && users.Contains(m.MessageId))
                .ToImmutableArray(),
            // Keep suppressed dependency IDs even if a message has been deleted.
            Suppressions = current.Suppressions
        };
    }
}

internal sealed class PlaygroundDisk
{
    internal const int MaximumBytes = 32 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new(ProfileJson.Strict) { MaxDepth = 32 };
    private readonly NativeConfiguration configuration;

    internal PlaygroundIdentity Identity { get; }

    internal PlaygroundDisk(NativeConfiguration configuration)
    {
        this.configuration = configuration;
        if (configuration.Profile is not { } profile)
            throw new InvalidOperationException("Playground 需要原生隔离资料环境。");
        Identity = new(profile.Manifest.ProfileId, profile.Manifest.StoreId);
    }

    // One disk per independent file group. Serialize the whole read/check/replace
    // transaction off the UI thread, including the potentially large DPAPI buffers.
    private readonly SemaphoreSlim serial = new(1, 1);

    internal Task<T> WithDirectory<T>(bool create, Func<string?, Task<T>> action, CancellationToken cancellation) =>
        NativeProfileAccess.RunFileAsync(configuration, serial, async root =>
        {
            cancellation.ThrowIfCancellationRequested();
            var folder = Path.Combine(root, "playground");
            using var pinned = WindowsPathPins.ProfileChild(folder, create);
            if (pinned is null) return await action(null).ConfigureAwait(false);
            configuration.Profile!.ValidateAccess();
            cancellation.ThrowIfCancellationRequested();
            return await action(folder).ConfigureAwait(false);
        }, cancellation);

    internal static byte[]? ReadBytes(string path, bool allowEmpty = false)
    {
        try
        {
            using var input = WindowsFilesystemIdentity.OpenChecked(path);
            if ((!allowEmpty && input.Length == 0) || input.Length > MaximumBytes + 65536)
                throw new InvalidDataException("Playground 文件大小不符合约定。");
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }
}
