using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TheOrder.Application;

namespace TheOrder.Platform.Windows;

internal enum PreferenceProblem { TooLarge, UnsupportedVersion, UnknownField, Identity, Malformed }

// The original wire object is flat. Read its ownership and preference from the same
// object, enforcing the complete v1 field set before applying each option's policy.
public abstract class FlatPreferencesStore<T> : IPreferenceStore<T>, IAsyncDisposable where T : class
{
    private sealed record Header(int Version, Guid ProfileId, Guid StoreId);
    private static readonly JsonSerializerOptions FieldsOnly = new() { RespectRequiredConstructorParameters = true };
    private static readonly HashSet<string> Names = ProfilePreferencesFile.JsonOptions.GetTypeInfo(typeof(T)).Properties
        .Select(p => p.Name).Concat([nameof(Header.Version), nameof(Header.ProfileId), nameof(Header.StoreId)]).ToHashSet(StringComparer.Ordinal);
    private readonly T fallback;
    private readonly ProfilePreferencesFile file;

    private protected FlatPreferencesStore(NativeConfiguration configuration, string name, string required, T fallback,
        Func<PersistenceStage, Task>? probe)
    {
        this.fallback = fallback;
        file = new(configuration, name, GetType(), required, probe);
    }

    private protected abstract PreferenceRead<T> Interpret(PreferenceProblem? problem, T value);
    private protected virtual void ValidateForSave(T value) { }

    public Task<PreferenceRead<T>> LoadAsync(CancellationToken cancellation = default) =>
        file.LoadAsync(new PreferenceRead<T>(fallback), Decode, cancellation);

    public Task SaveAsync(T preference, CancellationToken cancellation = default)
    {
        ValidateForSave(preference);
        return file.SaveAsync(profile =>
        {
            var header = new Header(1, profile.Manifest.ProfileId, profile.Manifest.StoreId);
            var output = JsonSerializer.SerializeToNode(header)!.AsObject();
            foreach (var field in JsonSerializer.SerializeToElement(preference).EnumerateObject())
                output.Add(field.Name, JsonValue.Create(field.Value));
            return output;
        }, Decode, read => (read.Warning, read.ReadOnly), cancellation);
    }

    private PreferenceRead<T> Decode(byte[] bytes, NativeProfileStore profile)
    {
        if (bytes.Length > ProfilePreferencesFile.MaximumBytes) return Interpret(PreferenceProblem.TooLarge, fallback);
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in root.EnumerateObject())
                if (!present.Add(field.Name)) throw new JsonException();
            if (!root.TryGetProperty("Version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var number) || number != 1) return Interpret(PreferenceProblem.UnsupportedVersion, fallback);
            if (!present.IsSubsetOf(Names)) return Interpret(PreferenceProblem.UnknownField, fallback);
            if (present.Count != Names.Count) throw new JsonException();
            var header = root.Deserialize<Header>(FieldsOnly)!;
            var value = root.Deserialize<T>(FieldsOnly)!;
            return header.ProfileId == profile.Manifest.ProfileId && header.StoreId == profile.Manifest.StoreId
                ? Interpret(null, value) : Interpret(PreferenceProblem.Identity, fallback);
        }
        catch (JsonException) { return Interpret(PreferenceProblem.Malformed, fallback); }
    }

    public ValueTask DisposeAsync() => file.DisposeAsync();
}
