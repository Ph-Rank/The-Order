using System.Collections.Immutable;
using TheOrder.Domain;

namespace TheOrder.Application;

public enum LibraryReadStatus { Loaded, ConfigurationError, MissingFile, InvalidData, ReadError }
public sealed record LibraryReadResult(LibraryReadStatus Status, ImmutableArray<LibraryEntry> Entries, string? Error)
{
    public bool IsSuccess => Status == LibraryReadStatus.Loaded;
    public static LibraryReadResult Failure(LibraryReadStatus status, string message) => new(status, [], message);
}
// The Windows adapter owns file access and validates isolation before opening any library.
public interface IIsolatedLibrarySource
{
    Stream OpenRead(string? explicitDirectory);
}
public sealed class DataIsolationException(string message) : Exception(message);
public sealed record NativeConfiguration(string? DataDirectory, bool Diagnostics = false, INativeProfileStore? Profile = null);
public enum NativeTheme { System, Light, Dark }
