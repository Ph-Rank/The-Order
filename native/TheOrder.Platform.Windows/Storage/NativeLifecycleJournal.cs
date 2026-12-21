namespace TheOrder.Platform.Windows;

// Optional bounded lifecycle journal. Only controlled level/type identifiers,
// no paths, exception messages, credentials or user content. No held OS handles.
public sealed class NativeLifecycleJournal(NativeProfileStore profile)
{
    private readonly object gate = new();
    private readonly Queue<string> warnings = new(8);

    public string RecentWarnings()
    {
        lock (gate) return string.Join('\n', warnings);
    }

    public void Write(string level, string? type = null)
    {
        lock (gate)
        {
            if (level is "Critical" or "Warning")
            {
                var kind = type is { Length: > 0 and <= 96 } && type.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
                    ? type
                    : "Lifecycle";
                if (warnings.Count == 8) warnings.Dequeue();
                warnings.Enqueue(FormattableString.Invariant($"{DateTimeOffset.UtcNow:u} {level} {kind}"));
            }
            try
            {
                if (level.Length > 32 || type?.Length > 128 || level.Any(c => !char.IsAsciiLetter(c)) ||
                    type?.Any(c => !char.IsAsciiLetterOrDigit(c)) == true)
                    return;
                profile.ValidateAccess();
                var root = NativeProfileAccess.Validate(profile.Configuration());
                using var held = WindowsPathPins.DirectoryChain(root);
                var path = Path.Combine(root, "native-runtime.log");
                var previous = "";
                if (File.Exists(path))
                {
                    using var input = WindowsFilesystemIdentity.OpenChecked(path);
                    if (input.Length < 65536)
                        using (var reader = new StreamReader(input)) previous = reader.ReadToEnd();
                }
                var line = $"{DateTimeOffset.UtcNow:O} {Environment.ProcessId} {level} {type ?? "Lifecycle"}\n";
                WindowsAtomicFile.WriteAsync(path, System.Text.Encoding.UTF8.GetBytes(previous + line))
                    .GetAwaiter().GetResult();
            }
            catch { /* Logging cannot prevent a safe startup/exit. */ }
        }
    }
}
