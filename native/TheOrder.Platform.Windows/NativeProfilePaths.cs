using TheOrder.Application;

namespace TheOrder.Platform.Windows;

public sealed record NativeProfileRequest(NativeProfileKind Kind, string Root, bool ExplicitProductionAuthorization = false,
    Guid? ExpectedProfileId = null, Guid? ExpectedStoreId = null);

public static class NativeProfilePaths
{
    // Merely computing these strings never probes, creates, enumerates or reads formal profiles.
    public static string LegacyRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KunGalManager");
    public static string ProductionRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheOrder", "Profiles", "Production");
    public static string DevelopmentRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheOrder", "Profiles", "Development");
    public static string BetaRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheOrder-Beta", "Profiles", "Beta");
    public static NativeProfileRequest Select(NativeProfileKind buildKind, string? explicitKind, string? explicitRoot, bool explicitProductionAuthorization = false)
    {
        var kind = buildKind;
        if (explicitKind is not null && (!Enum.TryParse(explicitKind, false, out kind) || !Enum.IsDefined(kind)))
            throw new NativeProfileException("InvalidProfileKind");
        if (buildKind == NativeProfileKind.Beta && (kind is not (NativeProfileKind.Beta or NativeProfileKind.Test) || explicitProductionAuthorization))
            throw new NativeProfileException("BetaCannotOpenStableProfile");
        if (kind == NativeProfileKind.Test && string.IsNullOrWhiteSpace(explicitRoot)) throw new NativeProfileException("TestRequiresExplicitRoot");
        if (explicitProductionAuthorization && kind != NativeProfileKind.Production) throw new NativeProfileException("ProductionAuthorizationKindMismatch");
        return new(kind, explicitRoot ?? (kind == NativeProfileKind.Beta ? BetaRoot : kind == NativeProfileKind.Production ? ProductionRoot : DevelopmentRoot), explicitProductionAuthorization);
    }
    public static string Validate(NativeProfileRequest request)
    {
        var root = ProfilePathGuard.Validate(request.Root, request.Kind, request.ExplicitProductionAuthorization);
        CheckChain(root); return root;
    }
    internal static void CheckChain(string root)
    {
        ProfilePathGuard.BeforeFilesystem();
        for (DirectoryInfo? directory = new(root); directory is not null; directory = directory.Parent)
        {
            // GetAttributes also detects dangling links; Directory.Exists alone does not.
            try { if ((File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0) throw new NativeProfileException("ProfileLinkForbidden"); }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
        }
    }
    internal static IsolatedLibraryPersistence.DirectoryPins CreateAndPinRoot(NativeProfileRequest request)
    {
        var root = Validate(request);
        var missing = new Stack<string>(); var ancestor = new DirectoryInfo(root);
        while (!ancestor.Exists) { missing.Push(ancestor.FullName); ancestor = ancestor.Parent ?? throw new NativeProfileException("InvalidProfileRoot"); }
        var held = IsolatedLibraryPersistence.PinDirectoryChain(ancestor.FullName);
        try
        {
            Validate(request);
            while (missing.TryPop(out var next))
            {
                Directory.CreateDirectory(next); CheckChain(next);
                held.AddRange(IsolatedLibraryPersistence.PinDirectoryChain(next)); CheckChain(next);
            }
            Validate(request); return held;
        }
        catch { held.Dispose(); throw; }
    }
    internal static bool Overlaps(string a, string b) => Within(a, b) || Within(b, a);
    private static bool Within(string a, string b) => b.Equals(a, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}

internal static class NativeProfileAccess
{
    // Callers own their admission queue. Recheck the lease after pinning the directory chain.
    internal static Task<T> RunPinnedAsync<T>(NativeConfiguration configuration, SemaphoreSlim queue,
        Func<string, T> operation, CancellationToken cancellation) =>
        WithPinnedProfileAsync(configuration, queue, root =>
        {
            cancellation.ThrowIfCancellationRequested();
            return operation(root);
        }, cancellation);

    internal static Task<T> RunCacheAsync<T>(NativeConfiguration configuration, string directoryName,
        SemaphoreSlim queue, Func<string, string, T> operation, CancellationToken cancellation) =>
        WithPinnedProfileAsync(configuration, queue, profile =>
        {
            var root = Path.Combine(profile, directoryName);
            using var held = IsolatedLibraryPersistence.PinProfileChild(root, create: true);
            cancellation.ThrowIfCancellationRequested();
            return operation(profile, root);
        }, cancellation);

    internal static async Task<T> WithPinnedProfileAsync<T>(NativeConfiguration configuration, SemaphoreSlim queue,
        Func<string, T> operation, CancellationToken cancellation)
    {
        await queue.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var root = Validate(configuration);
                using var held = IsolatedLibraryPersistence.PinDirectoryChain(root);
                Validate(configuration);
                return operation(root);
            }, cancellation).ConfigureAwait(false);
        }
        finally { queue.Release(); }
    }
    internal static async Task<T> RunUserDataAsync<T>(NativeConfiguration configuration, SemaphoreSlim queue,
        string missingProfile, string storageError, Func<string, NativeProfileStore, Task<T>> operation,
        CancellationToken cancellation)
    {
        if (configuration.Profile is not NativeProfileStore profile) throw new IOException(missingProfile);
        await queue.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            // Once admitted, the operation controls cancellation up to the atomic replace point.
            return await Task.Run(async () =>
            {
                var root = Validate(configuration);
                using var held = IsolatedLibraryPersistence.PinDirectoryChain(root);
                profile.ValidateAccess();
                return await operation(root, profile).ConfigureAwait(false);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is NativeProfileException or DataIsolationException or System.Text.Json.JsonException or ArgumentException)
        { throw new IOException(storageError, e); }
        finally { queue.Release(); }
    }

    public static string Validate(NativeConfiguration configuration)
    {
        if (configuration.Profile is not { } profile) return IsolatedLibrarySource.ValidateDirectory(configuration.DataDirectory);
        profile.ValidateAccess();
        if (!string.Equals(profile.Root, configuration.DataDirectory, StringComparison.OrdinalIgnoreCase)) throw new NativeProfileException("ProfileConfigurationMismatch");
        return profile.Root;
    }
}
