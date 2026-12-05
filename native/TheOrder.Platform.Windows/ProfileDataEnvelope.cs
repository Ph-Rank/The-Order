using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using TheOrder.Application;

namespace TheOrder.Platform.Windows;

internal sealed record ProfileDataEnvelope(int Version, string Kind, Guid ProfileId, Guid StoreId, string Key, string Hash, byte[] Payload)
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 32
    };

    internal static byte[] Encode(NativeProfileStore profile, string kind, string key, byte[] payload) =>
        JsonSerializer.SerializeToUtf8Bytes(new ProfileDataEnvelope(1, kind, profile.Manifest.ProfileId,
            profile.Manifest.StoreId, key, Convert.ToHexString(SHA256.HashData(payload)), payload), Options);

    internal bool Matches(NativeProfileStore profile, string kind) =>
        Version == 1 && Kind == kind && ProfileId == profile.Manifest.ProfileId && StoreId == profile.Manifest.StoreId;

    internal bool ValidPayload(int maximumBytes) =>
        Payload is { Length: > 0 } && Payload.Length <= maximumBytes && Hash == Convert.ToHexString(SHA256.HashData(Payload));

    internal static T? Decode<T>(byte[] bytes, string formatError)
    {
        try
        {
            // Validate all nested names, including values the typed record mapper skips.
            using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 32, AllowDuplicateProperties = false });
            return document.RootElement.Deserialize<T>(Options);
        }
        catch (JsonException e) { throw new IOException(formatError, e); }
    }

    internal static Task WriteAsync(string target, byte[] bytes, Func<PersistenceStage, Task>? probe,
        Action recheck, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return WindowsAtomicFile.WriteAsync(target, bytes, async stage =>
        {
            if (probe is not null) await probe(stage).ConfigureAwait(false);
            if (stage is PersistenceStage.BeforeTempWrite or PersistenceStage.BeforeReplace) cancellation.ThrowIfCancellationRequested();
            // After entering replacement the persisted value must not be reported as rolled back.
            if (stage == PersistenceStage.BeforeReplace) recheck();
        });
    }
}
