using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheOrder.Platform.Windows;

// Optional companion, bound to the existing profile/store lease; no legacy component migration.
public sealed class WindowsNextMoeAuthStore(NativeConfiguration configuration) : INextMoeAuthStore
{
    private sealed record Envelope(int Schema, Guid ProfileId, Guid StoreId, NextMoeAuthRecord Record);

    private static readonly JsonSerializerOptions Json = new(ProfileJson.Strict)
    {
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter() }
    };
    private const string FileName = "native-nextmoe-auth.dpapi";
    private readonly ProfileAccountFile file = ProfileAccountFile.NextMoe(configuration, 131072);

    public Task<NextMoeAuthRecord?> LoadAsync(CancellationToken cancellation) =>
        file.ReadAsync(FileName, static (profile, encrypted) =>
        {
            if (encrypted.Length == 0) throw new JsonException();
            var envelope = WindowsDataProtection.ReadJson<Envelope>(encrypted, Json) ?? throw new JsonException();
            if (envelope.Schema != 1 || envelope.ProfileId != profile.Manifest.ProfileId ||
                envelope.StoreId != profile.Manifest.StoreId
                || envelope.Record is null)
                throw new JsonException();
            NextMoeAuthValidation.Validate(envelope.Record);
            return envelope.Record;
        }, cancellation);

    public Task SaveAsync(NextMoeAuthRecord record, CancellationToken cancellation) =>
        file.SaveAsync(FileName, profile =>
        {
            NextMoeAuthValidation.Validate(record);
            var envelope = new Envelope(1, profile.Manifest.ProfileId, profile.Manifest.StoreId, record);
            return WindowsDataProtection.EncryptAndClear(JsonSerializer.SerializeToUtf8Bytes(envelope, Json), 65536);
        }, cancellation);
}
