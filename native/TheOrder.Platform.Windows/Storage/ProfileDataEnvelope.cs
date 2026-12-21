using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheOrder.Platform.Windows;

// Local versioned records reject unknown fields and missing non-optional parameters.
// String enums, lower depth limits and legacy field names belong to the individual format.
internal static class ProfileJson
{
    public static readonly JsonSerializerOptions Strict = new()
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    static ProfileJson() => Strict.MakeReadOnly();
}

internal sealed record ProfileDataEnvelope(int Version, string Kind, Guid ProfileId, Guid StoreId,
    string Key, string Hash, byte[] Payload)
{
    internal static readonly JsonSerializerOptions Options = new(ProfileJson.Strict) { MaxDepth = 32 };

    internal static byte[] Encode(NativeProfileStore profile, string kind, string key, byte[] payload) =>
        JsonSerializer.SerializeToUtf8Bytes(new ProfileDataEnvelope(1, kind, profile.Manifest.ProfileId,
            profile.Manifest.StoreId, key, Sha256Hex.Bytes(payload), payload), Options);

    internal static byte[]? ReadBytes(string path, int maximum, string label)
    {
        try
        {
            using var file = WindowsFilesystemIdentity.OpenChecked(path);
            if (file.Length < 1 || file.Length > maximum)
                throw new IOException(label + "文件大小无效，原文件保留。");
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal static void RequireUnchanged(string path, byte[]? original, int maximum, string label)
    {
        if (!original.AsSpan().SequenceEqual(ReadBytes(path, maximum, label)))
            throw new IOException(label + "记录已改变，请重新读取后再保存。");
    }

    internal static ProfileDataEnvelope Read(byte[] bytes, NativeProfileStore profile, string kind,
        string? key, string label)
    {
        var saved = Decode<ProfileDataEnvelope>(bytes, label);
        if (saved is not { Version: 1, Payload.Length: > 0 } || saved.ProfileId != profile.Manifest.ProfileId
            || saved.StoreId != profile.Manifest.StoreId || saved.Kind != kind || key is not null && saved.Key != key
            || saved.Hash != Sha256Hex.Bytes(saved.Payload))
            throw new IOException(label + "文件身份或校验无效，原文件保留。");
        return saved;
    }

    internal static T? Decode<T>(byte[] bytes, string label)
    {
        try
        {
            // Validate all nested names, including values the typed record mapper skips.
            using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 32, AllowDuplicateProperties = false });
            return document.RootElement.Deserialize<T>(Options);
        }
        catch (JsonException e)
        {
            throw new IOException(label + "文件格式不可读取，原文件保留。", e);
        }
    }
}

// One pinned user-data transaction. The profile queue covers cooperating writers;
// a different valid record appearing during staging must also stop replacement.
internal sealed class ProfileDataFile<T>(NativeProfileStore profile, string path, string kind, string key,
    int maximum, string label, Func<PersistenceStage, Task>? probe) where T : class
{
    private readonly (byte[]? Bytes, T? Value) original = Open(profile, path, kind, key, maximum, label);

    public T? Value => original.Value;

    private static (byte[]?, T?) Open(NativeProfileStore profile, string path, string kind, string key,
        int maximum, string label)
    {
        var bytes = ProfileDataEnvelope.ReadBytes(path, maximum, label);
        if (bytes is null) return default;
        var envelope = ProfileDataEnvelope.Read(bytes, profile, kind, key, label);
        var value = ProfileDataEnvelope.Decode<T>(envelope.Payload, label) ?? throw new IOException(label + "文件内容缺失。");
        return (bytes, value);
    }

    public Task ReplaceAsync(T next, CancellationToken cancellation)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(next, ProfileDataEnvelope.Options);
        var bytes = ProfileDataEnvelope.Encode(profile, kind, key, payload);
        if (bytes.Length > maximum) throw new IOException(label + "记录超过单文件边界，原内容保留。");
        return WindowsAtomicFile.WriteVerifiedAsync(path, bytes, probe, cancellation.ThrowIfCancellationRequested, () =>
        {
            profile.ValidateAccess();
            ProfileDataEnvelope.RequireUnchanged(path, original.Bytes, maximum, label);
        });
    }
}
