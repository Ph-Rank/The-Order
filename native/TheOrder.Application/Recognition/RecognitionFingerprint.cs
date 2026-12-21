using System.Security.Cryptography;
using System.Text.Json;

namespace TheOrder.Application;

public static class RecognitionFingerprint
{
    // Original persisted identity format: electron-review-identity-v1.
    private const string EvidenceVersion = "native-local-evidence-v3";
    private static readonly JsonSerializerOptions Options = new() { Converters = { LegacyJson.Utf16 } };

    internal static byte[] SerializeIdentity(LibraryEntry entry) => JsonSerializer.SerializeToUtf8Bytes(new object?[] {
        entry.Name, entry.NameIsCustom, entry.Metadata?.Id, entry.PreferredInstallationId,
        entry.Installations.Select(i => new object?[] { i.Id, i.Folder, i.Executable }).ToArray()
    }, Options);

    public static string Identity(LibraryEntry entry) => Hash(SerializeIdentity(entry));

    // File identity, selected byte digest and directory observations are supplied by bounded IO.
    // This is an input comparison, never a capability authorizing a library transaction.
    public static string Evidence(IEnumerable<string> observations) => Hash(JsonSerializer.SerializeToUtf8Bytes(
        new object[] { EvidenceVersion, observations.Order(StringComparer.Ordinal).ToArray() }, Options));

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
