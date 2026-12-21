using System.Text.Json;

namespace TheOrder.Platform.Windows;

public sealed class WindowsFeedbackCredentials(NativeConfiguration configuration) : IFeedbackCredentialStore
{
    private const int MaximumBytes = 8192;
    private const string FileName = "native-feedback-github.dpapi";

    private sealed record Envelope(int Schema, Guid ProfileId, Guid StoreId, FeedbackCredential Credential);

    private readonly ProfileAccountFile file = new(configuration, MaximumBytes,
        static () => new FeedbackException(FeedbackFailure.Storage));

    public Task<FeedbackCredential?> LoadAsync(CancellationToken cancellation) =>
        file.ReadAsync(FileName, static (profile, encrypted) =>
        {
            if (encrypted.Length == 0) return null;
            var envelope = WindowsDataProtection.ReadJson<Envelope>(encrypted);
            if (envelope is not { Schema: 1, Credential: { } credential } ||
                envelope.ProfileId != profile.Manifest.ProfileId || envelope.StoreId != profile.Manifest.StoreId ||
                !credential.IsValid())
                throw new JsonException();
            return credential;
        }, cancellation);

    public Task SaveAsync(FeedbackCredential credential, CancellationToken cancellation) =>
        file.SaveAsync(FileName, profile =>
        {
            if (!credential.IsValid()) throw new JsonException();
            var envelope = new Envelope(1, profile.Manifest.ProfileId, profile.Manifest.StoreId, credential);
            return WindowsDataProtection.EncryptAndClear(JsonSerializer.SerializeToUtf8Bytes(envelope));
        }, cancellation);

    public Task ClearAsync(CancellationToken cancellation) => file.SaveAsync(FileName, static _ => [], cancellation);
}
