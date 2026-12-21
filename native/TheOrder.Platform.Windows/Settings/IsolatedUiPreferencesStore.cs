using System.Text.Json;
using System.Collections.Immutable;

namespace TheOrder.Platform.Windows;

// Separate native UI preferences, never legacy settings.json, credentials or per-game fields.
public sealed class IsolatedUiPreferencesStore(NativeConfiguration configuration) : IUiPreferencesStore
{
    private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };
    private const string FileName = ProfileComponents.Preferences;

    private sealed record StoredPreferences(NativeTheme Theme, string Layout, string Sort,
        ImmutableArray<SavedFilter> SavedFilters);

    private sealed record Envelope(int Version, StoredPreferences Preferences)
    {
        public ClientPreferences Read()
        {
            var result = new ClientPreferences(Preferences.Theme, Preferences.Layout, Preferences.Sort,
                Preferences.SavedFilters);
            PreferenceValidation.Validate(result);
            return result;
        }
    }

    private static readonly JsonSerializerOptions Strict = new(ProfileJson.Strict) { IgnoreReadOnlyProperties = true };
    private readonly SemaphoreSlim queue = new(1, 1);

    internal static byte[] Encode(ClientPreferences preferences)
    {
        PreferenceValidation.Validate(preferences);
        return JsonSerializer.SerializeToUtf8Bytes(new Envelope(1,
            new(preferences.Theme, preferences.Layout, preferences.Sort, preferences.Filters)), Options);
    }

    internal static ClientPreferences Decode(byte[] bytes)
    {
        if (bytes.Length > 200000) throw new InvalidDataException(UiText.Get("界面偏好过大。"));
        Envelope envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(bytes, Strict) ??
                throw new InvalidDataException(UiText.Get("界面偏好无效。"));
        }
        catch (JsonException e)
        {
            try
            {
                using var document = JsonDocument.Parse(bytes);
            }
            catch (JsonException)
            {
                throw new InvalidDataException(UiText.Get("界面偏好损坏。"), e);
            }
            throw new NativeProfileException("UnsupportedPreferenceSchema");
        }
        if (envelope.Version != 1 || envelope.Preferences is null)
            throw new NativeProfileException("UnsupportedPreferenceVersion");
        return envelope.Read();
    }

    public Task<ClientPreferences> LoadAsync(CancellationToken cancellation) => RunAsync(root =>
    {
        if (configuration.Profile is { } profile)
            return Decode(profile.ReadComponent(FileName) ?? throw new InvalidDataException("Missing preferences"));
        var file = Path.Combine(root, FileName);
        try
        {
            using var stream = WindowsFilesystemIdentity.OpenChecked(file);
            if (stream.Length > 200000) throw new InvalidDataException(UiText.Get("界面偏好过大，旧文件未覆盖。"));
            var envelope = JsonSerializer.Deserialize<Envelope>(stream, Options) ??
                throw new InvalidDataException(UiText.Get("界面偏好无效。"));
            if (envelope.Version != 1 || envelope.Preferences is null)
                throw new InvalidDataException(UiText.Get("不支持此界面偏好版本。"));
            return envelope.Read();
        }
        catch (FileNotFoundException)
        {
            return new();
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(UiText.Get("界面偏好格式损坏，旧文件未覆盖。"), error);
        }
    }, cancellation);

    public Task SaveAsync(ClientPreferences preferences, CancellationToken cancellation) =>
        NativeProfileAccess.RunFileAsync(configuration, queue, root =>
        {
            var bytes = Encode(preferences);
            if (bytes.Length > 200000) throw new InvalidDataException(UiText.Get("界面偏好过大，未保存。"));
            return NativeProfileAccess.WriteComponentAsync(configuration, root, FileName, bytes);
        }, cancellation);

    private Task<T> RunAsync<T>(Func<string, T> action, CancellationToken cancellation)
        => NativeProfileAccess.WithPinnedProfileAsync(configuration, queue, action, cancellation);
}
