namespace TheOrder.Platform.Windows;

public sealed record NativeProfileRequest(NativeProfileKind Kind, string Root,
    bool ExplicitProductionAuthorization = false,
    Guid? ExpectedProfileId = null, Guid? ExpectedStoreId = null);

public static class NativeProfilePaths
{
    // Merely computing these strings never probes, creates, enumerates or reads formal profiles.
    public static string LegacyRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KunGalManager");
    public static string ProductionRoot => Path.Combine(Environment
        .GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheOrder", "Profiles", "Production");
    public static string DevelopmentRoot => Path.Combine(Environment
        .GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheOrder", "Profiles", "Development");
    public static string BetaRoot => Path.Combine(Environment
        .GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheOrder-Beta", "Profiles", "Beta");

    public static NativeProfileRequest Select(NativeProfileKind buildKind, string? explicitKind,
        string? explicitRoot, bool explicitProductionAuthorization = false)
    {
        var kind = buildKind;
        if (explicitKind is not null && (!Enum.TryParse(explicitKind, false, out kind) || !Enum.IsDefined(kind)))
            throw new NativeProfileException("InvalidProfileKind");
        if (buildKind == NativeProfileKind.Beta
            && (kind is not (NativeProfileKind.Beta or NativeProfileKind.Test) || explicitProductionAuthorization))
            throw new NativeProfileException("BetaCannotOpenStableProfile");
        if (kind == NativeProfileKind.Test && string.IsNullOrWhiteSpace(explicitRoot))
            throw new NativeProfileException("TestRequiresExplicitRoot");
        if (explicitProductionAuthorization && kind != NativeProfileKind.Production)
            throw new NativeProfileException("ProductionAuthorizationKindMismatch");
        return new(kind, explicitRoot ?? (kind == NativeProfileKind.Beta
            ? BetaRoot
            : kind == NativeProfileKind.Production
                ? ProductionRoot
                : DevelopmentRoot), explicitProductionAuthorization);
    }

    public static string Validate(NativeProfileRequest request)
    {
        var root = ProfilePathGuard.Validate(request.Root, request.Kind, request.ExplicitProductionAuthorization);
        CheckChain(root);
        return root;
    }

    public static void CheckChain(string root)
    {
        ProfilePathGuard.BeforeFilesystem();
        for (DirectoryInfo? directory = new(root); directory is not null; directory = directory.Parent)
        {
            // GetAttributes also detects dangling links; Directory.Exists alone does not.
            try
            {
                if ((File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new NativeProfileException("ProfileLinkForbidden");
            }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
        }
    }

    internal static WindowsPathPins CreateAndPinRoot(NativeProfileRequest request)
    {
        var root = Validate(request);
        var missing = new Stack<string>();
        var ancestor = new DirectoryInfo(root);
        while (!ancestor.Exists)
        {
            missing.Push(ancestor.FullName);
            ancestor = ancestor.Parent ?? throw new NativeProfileException("InvalidProfileRoot");
        }
        var held = WindowsPathPins.DirectoryChain(ancestor.FullName);
        try
        {
            Validate(request);
            while (missing.TryPop(out var next))
            {
                Directory.CreateDirectory(next);
                CheckChain(next);
                held.AddDirectory(next);
                CheckChain(next);
            }
            Validate(request);
            return held;
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    internal static bool Overlaps(string a, string b) => Within(a, b) || Within(b, a);

    private static bool Within(string a, string b) => b.Equals(a, StringComparison.OrdinalIgnoreCase) ||
        b.StartsWith(a.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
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
        SemaphoreSlim queue, Func<string, string, Task<T>> operation, CancellationToken cancellation) =>
        RunFileAsync(configuration, queue, async profile =>
        {
            var root = Path.Combine(profile, directoryName);
            using var held = WindowsPathPins.ProfileChild(root, create: true);
            cancellation.ThrowIfCancellationRequested();
            return await operation(profile, root).ConfigureAwait(false);
        }, cancellation);

    internal static Task<T> WithPinnedProfileAsync<T>(NativeConfiguration configuration, SemaphoreSlim queue,
        Func<string, T> operation, CancellationToken cancellation) =>
        RunFileAsync(configuration, queue, root => Task.FromResult(operation(root)), cancellation);

    internal static async Task<T> RunFileAsync<T>(NativeConfiguration configuration, SemaphoreSlim queue,
        Func<string, Task<T>> operation, CancellationToken cancellation)
    {
        using var queueLease = await SemaphoreLease.EnterAsync(queue, cancellation).ConfigureAwait(false);
        return await PinnedAsync(configuration, operation, cancellation).ConfigureAwait(false);
    }

    // Hold the entire chain through the last await, including the atomic replacement.
    internal static Task<T> PinnedAsync<T>(NativeConfiguration configuration, Func<string, Task<T>> operation,
        CancellationToken cancellation = default) => Task.Run(async () =>
    {
        var root = Validate(configuration);
        using var held = WindowsPathPins.DirectoryChain(root);
        Validate(configuration);
        return await operation(root).ConfigureAwait(false);
    }, cancellation);

    // The parent is already pinned by PinnedAsync. Pin only this direct child;
    // the handle and ownership check must outlive any asynchronous replacement.
    internal static async Task<T> InChildAsync<T>(NativeProfileStore profile, string directory, bool create, T missing,
        Func<string, NativeProfileStore, Task<T>> operation, CancellationToken cancellation)
    {
        if (directory is "" or "." or ".." || Path.GetFileName(directory) != directory || directory.Contains(':'))
            throw new InvalidDataException("Invalid profile folder.");
        var root = Path.Combine(profile.Root, directory);
        NativeProfilePaths.CheckChain(root);
        using var child = WindowsPathPins.ProfileChild(root, create);
        if (child is null) return missing;
        profile.ValidateAccess();
        cancellation.ThrowIfCancellationRequested();
        return await operation(root, profile).ConfigureAwait(false);
    }

    internal static async Task<T> RunUserDataAsync<T>(NativeConfiguration configuration, SemaphoreSlim queue,
        string missingProfile, string storageError, string directory, bool create, T missing,
        Func<string, NativeProfileStore, Task<T>> operation,
        CancellationToken cancellation)
    {
        if (configuration.Profile is not { } profile)
            throw new IOException(missingProfile);
        using var queueLease = await SemaphoreLease.EnterAsync(queue, cancellation).ConfigureAwait(false);
        try
        {
            // Once admitted, the operation controls cancellation up to the atomic replace point.
            return await PinnedAsync(configuration,
                _ => InChildAsync(profile, directory, create, missing, operation, cancellation)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is NativeProfileException or DataIsolationException or
            System.Text.Json.JsonException or ArgumentException)
        {
            throw new IOException(storageError, e);
        }
    }

    // Versioned profiles own validation, backup and commit. Only the isolated flat
    // format uses a raw file; never fall back to it after a profile error.
    internal static async Task<bool> WriteComponentAsync(NativeConfiguration configuration, string root, string name,
        ReadOnlyMemory<byte> bytes, CancellationToken cancellation = default)
    {
        if (configuration.Profile is { } profile)
            profile.WriteComponent(name, bytes);
        else
            await WindowsAtomicFile.WriteAsync(Path.Combine(root, name), bytes,
                cancellation: cancellation).ConfigureAwait(false);
        return true;
    }

    public static string Validate(NativeConfiguration configuration)
    {
        if (configuration.Profile is not { } profile)
            return IsolatedLibrarySource.ValidateDirectory(configuration.DataDirectory);
        profile.ValidateAccess();
        if (!string.Equals(profile.Root, configuration.DataDirectory, StringComparison.OrdinalIgnoreCase))
            throw new NativeProfileException("ProfileConfigurationMismatch");
        return profile.Root;
    }
}
