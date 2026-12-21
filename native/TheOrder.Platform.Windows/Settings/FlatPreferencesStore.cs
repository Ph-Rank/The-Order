using System.Text.Json;

namespace TheOrder.Platform.Windows;

internal enum PreferenceProblem { TooLarge, UnsupportedVersion, UnknownField, Identity, Malformed }

// The original wire object is flat. Read its ownership and preference from the same
// object, enforcing the complete v1 field set before applying each option's policy.
public abstract class FlatPreferencesStore<T> : IPreferenceStore<T>, IAsyncDisposable where T : class
{
    private sealed record Header(int Version, Guid ProfileId, Guid StoreId);

    private static readonly JsonSerializerOptions FieldsOnly = new() { RespectRequiredConstructorParameters = true };
    private static readonly HashSet<string> Names = ProfileJson.Strict.GetTypeInfo(typeof(T)).Properties
        .Select(p => p.Name).Concat([nameof(Header.Version), nameof(Header.ProfileId), nameof(Header.StoreId)])
        .ToHashSet(StringComparer.Ordinal);
    private readonly HashSet<string> requiredFields;
    private readonly T fallback;
    private readonly ProfilePreferencesFile file;

    private protected FlatPreferencesStore(NativeConfiguration configuration, string name, string required, T fallback,
        Func<PersistenceStage, Task>? probe, params string[] optionalFields)
    {
        this.fallback = fallback;
        requiredFields = Names.Except(optionalFields, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        file = new(configuration, name, GetType(), required, probe);
    }

    private protected abstract PreferenceRead<T> Interpret(PreferenceProblem? problem, T value);

    // Only syntactically damaged preferences can be replaced. A newer or foreign
    // file has an owner and must stay read-only even when its fallback is usable.
    private protected PreferenceRead<T> UseDefault(PreferenceProblem problem, string name, string effect,
        bool localize = true)
    {
        var reason = problem switch
        {
            PreferenceProblem.TooLarge => "文件过大",
            PreferenceProblem.UnsupportedVersion => "版本不受支持",
            PreferenceProblem.UnknownField => "包含不受支持的字段",
            PreferenceProblem.Identity => "不属于当前资料",
            PreferenceProblem.Malformed => "格式损坏",
            _ => throw new InvalidOperationException()
        };
        bool protect = problem != PreferenceProblem.Malformed;
        var message = name + reason + "，" + effect + (protect ? "；原文件保留。" : "；可重新选择。");
        return new(fallback, localize ? UiText.Get(message) : message, protect);
    }

    private protected virtual void ValidateForSave(T value) { }

    public Task<PreferenceRead<T>> LoadAsync(CancellationToken cancellation = default) =>
        file.LoadAsync(new PreferenceRead<T>(fallback), Decode, cancellation);

    public Task SaveAsync(T preference, CancellationToken cancellation = default)
    {
        ValidateForSave(preference);
        return file.SaveAsync(profile =>
        {
            var output = JsonSerializer.SerializeToNode(preference)!.AsObject();
            output.Insert(0, nameof(Header.Version), 1);
            output.Insert(1, nameof(Header.ProfileId), profile.Manifest.ProfileId);
            output.Insert(2, nameof(Header.StoreId), profile.Manifest.StoreId);
            return output;
        }, Decode, cancellation);
    }

    private PreferenceRead<T> Decode(byte[] bytes, NativeProfileStore profile)
    {
        if (bytes.Length > ProfilePreferencesFile.MaximumBytes)
            return Interpret(PreferenceProblem.TooLarge, fallback);
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in root.EnumerateObject())
                if (!present.Add(field.Name)) throw new JsonException();
            if (!root.TryGetProperty("Version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var number) || number != 1)
                return Interpret(PreferenceProblem.UnsupportedVersion, fallback);
            if (!present.IsSubsetOf(Names)) return Interpret(PreferenceProblem.UnknownField, fallback);
            if (!requiredFields.IsSubsetOf(present)) throw new JsonException();
            var header = root.Deserialize<Header>(FieldsOnly)!;
            var value = root.Deserialize<T>(FieldsOnly)!;
            return header.ProfileId == profile.Manifest.ProfileId && header.StoreId == profile.Manifest.StoreId
                ? Interpret(null, value) : Interpret(PreferenceProblem.Identity, fallback);
        }
        catch (JsonException)
        {
            return Interpret(PreferenceProblem.Malformed, fallback);
        }
    }

    public ValueTask DisposeAsync() => file.DisposeAsync();
}
