namespace TheOrder.Platform.Windows;

// Only the profile owner releases its lease. The raw Test data directory
// remains available to isolated tools that do not open a native profile.
public sealed record NativeConfiguration(string? DataDirectory, bool Diagnostics = false,
    NativeProfileStore? Profile = null);
