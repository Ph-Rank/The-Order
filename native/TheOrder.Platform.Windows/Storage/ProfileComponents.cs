using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using TheOrder.Domain;

namespace TheOrder.Platform.Windows;

// These five entries make up the version 1 store. The profile owner checks
// the identity envelope before handing a component's payload to its codec.
internal static class ProfileComponents
{
    public const string Library = "library.json";
    public const string Preferences = "native-ui.json";
    public const string OnlineKey = "native-online-key.dpapi";
    public const string Recognition = "native-recognition.json";
    public const string LaunchPositions = "native-launch-positions.dpapi";
    public const string InitialStamp = "2000-01-01T00:00:00.000Z";

    public static ImmutableArray<string> All { get; } = [Library, Preferences, OnlineKey, Recognition, LaunchPositions];

    public static byte[] InitialValue(string name, ILibraryCodec codec) => name switch
    {
        Library => codec.Encode([], InitialStamp),
        Preferences => IsolatedUiPreferencesStore.Encode(new()),
        OnlineKey or Recognition or LaunchPositions => [],
        _ => throw new NativeProfileException("UnknownComponent")
    };

    private static readonly JsonSerializerOptions ReviewOptions = new(ProfileJson.Strict)
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } };

    public static void ValidateReviews(byte[] bytes)
    {
        if (bytes.Length == 0) return;
        try
        {
            var file = JsonSerializer.Deserialize<RecognitionReviewFile>(bytes, ReviewOptions);
            if (file is null || file.Version != RecognitionReviewFile.CurrentVersion || file.Reviews.IsDefault)
                throw new NativeProfileException("UnsupportedReviewSchema");
        }
        catch (JsonException)
        {
            throw new NativeProfileException("UnsupportedReviewSchema");
        }
    }

    public static LibraryContents ValidateLibrary(byte[] bytes, string digest, ILibraryCodec codec)
    {
        JsonDocument input;
        try
        {
            input = JsonDocument.Parse(bytes);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Corrupt library payload", e);
        }
        using (input)
        {
            var root = input.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid library object");
            if (root.TryGetProperty("format", out var format)
                && (format.ValueKind != JsonValueKind.String || format.GetString() != "kun-gal-manager")
                || root.TryGetProperty("version", out var version) && (version.ValueKind != JsonValueKind.Number ||
                    !version.TryGetInt32(out var number) || number != 1))
                throw new NativeProfileException("UnsupportedLibraryFormat");
            // For our own documents replay the stamp to compare exact canonical bytes.
            // Only the fixed-width ASCII format has the same 32 MiB cost as the probe.
            var stamp = root.TryGetProperty("exportedAt", out var date) && date.ValueKind == JsonValueKind.String
                && date.TryGetDateTimeOffset(out _) && date.GetString() is { Length: 24 } value ? value : InitialStamp;
            var read = codec.Inspect(bytes, stamp);
            if (read.Access == LibraryAccess.ValidReadOnly)
                throw new NativeProfileException("UnsupportedLibrarySchema");
            if (read.Access == LibraryAccess.InvalidInput)
                throw new InvalidDataException("Native library invalid");
            if (!bytes.AsSpan().SequenceEqual(read.WritableBytes))
                RejectUnknownFields(root, read.WritableBytes!);
            else if (codec.PreparedDigest == digest)
                return new(read.Entries, read.Folders);
            return default;
        }
    }

    private static void RejectUnknownFields(JsonElement input, byte[] canonical)
    {
        using var b = JsonDocument.Parse(canonical);
        Compare(input, b.RootElement);
        static void Compare(JsonElement a, JsonElement b)
        {
            if (a.ValueKind == JsonValueKind.Object && b.ValueKind == JsonValueKind.Object)
            {
                // Our writer emits unique fields in canonical order. Compare that common
                // path in one pass; imported objects can omit fields or use a different order.
                var expected = b.EnumerateObject();
                HashSet<string>? names = null;
                int matched = 0;
                foreach (var p in a.EnumerateObject())
                {
                    string name = p.Name;
                    JsonElement q;
                    if (names is null && expected.MoveNext() && expected.Current.NameEquals(name))
                    {
                        matched++;
                        q = expected.Current.Value;
                    }
                    else
                    {
                        names ??= b.EnumerateObject().Take(matched).Select(property => property.Name)
                            .ToHashSet(StringComparer.Ordinal);
                        if (!names.Add(name)) throw new NativeProfileException("DuplicateLibraryField");
                        if (!b.TryGetProperty(name, out q)) throw new NativeProfileException("UnknownLibraryField");
                    }
                    Compare(p.Value, q);
                }
            }
            else if (a.ValueKind == JsonValueKind.Array && b.ValueKind == JsonValueKind.Array)
            {
                // Lossy normalization is not an accepted native bootstrap source.
                if (a.GetArrayLength() != b.GetArrayLength())
                    throw new NativeProfileException("NoncanonicalLibraryArray");
                // JsonElement's indexer walks variable-sized children from the array start.
                // Sequential enumerators keep complete validation linear for large history arrays.
                var left = a.EnumerateArray();
                var right = b.EnumerateArray();
                while (left.MoveNext())
                {
                    right.MoveNext();
                    Compare(left.Current, right.Current);
                }
            }
        }
    }
}
