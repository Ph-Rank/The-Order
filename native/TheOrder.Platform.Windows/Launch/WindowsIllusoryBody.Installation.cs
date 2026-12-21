using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Windows.ApplicationModel;
using Windows.Management.Deployment;
using static TheOrder.Application.IllusoryBodyRelease;

namespace TheOrder.Platform.Windows;

public sealed record IllusoryBodyPluginState(IllusoryBodyAvailability Availability, string? Version,
    PreferenceRead<IllusoryBodyPreference> Settings);

public sealed partial class WindowsIllusoryBody
{
    private const string RegistrationScript = "Register-Player.ps1";
    private const string VolumeReceipt = "NTFS-VOLUMES.txt";

    private string ProfileDirectory => Path.GetFullPath(profileDirectory);
    private string PluginDirectory => Path.Combine(ProfileDirectory, "IllusoryBody.Official");
    private string ReceiptPath => Path.Combine(PluginDirectory, "installed.json");

    private static string RuntimePath(Player build) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VNUpscaler.TheOrder", "Runtime", build.IdentityRevision);

    internal sealed record Receipt(string ArchiveSha256, string IdentitySha256, bool OwnsRegistration, bool OwnsRuntime)
    {
        // An older player may be used or upgraded only under our own registration.
        internal Player? Build => Matches(Pinned.Current) ? Pinned.Current
            : OwnsRegistration && Matches(Pinned.Previous) ? Pinned.Previous : null;

        private bool Matches(Player build) => ArchiveSha256 == build.ArchiveSha256 &&
            IdentitySha256 == build.IdentityArchiveSha256;
    }

    private sealed record Installation(Receipt Registration, Player Build, Dictionary<string, string> Manifest)
    {
        public string Runtime { get; } = RuntimePath(Build);
    }

    private static Package? FindRegisteredPackage() => new PackageManager()
        .FindPackagesForUser("", IllusoryBodyRelease.PackageFamily)
        .SingleOrDefault(package => !package.IsFramework && !package.IsResourcePackage);

    private static bool MatchesPackage(Package package, Player build) =>
        package.Id.Publisher == "CN=VN Upscaler" && package.IsDevelopmentMode && package.Status.VerifyIsOK() &&
        MatchesRuntime(package.Id.FullName, package.InstalledLocation.Path, build);

    internal static bool MatchesRuntime(string fullName, string path, Player build) =>
        fullName == build.PackageFullName && string.Equals(Path.TrimEndingDirectorySeparator(path),
            RuntimePath(build), StringComparison.OrdinalIgnoreCase);

    private static Package? FindMatchingPackage(Player build) =>
        FindRegisteredPackage() is { } package && MatchesPackage(package, build) ? package : null;

    private (Receipt Registration, Player Build)? ReadReceipt()
    {
        if (!File.Exists(ReceiptPath)) return null;
        using var stream = WindowsFilesystemIdentity.OpenChecked(ReceiptPath);
        if (stream.Length is < 1 or > 4096) throw new InvalidDataException("超分插件安装记录无效。");
        var receipt = JsonSerializer.Deserialize<Receipt>(stream);
        if (receipt?.Build is not { } build)
            throw new InvalidDataException("超分插件安装记录与发行包不符。");
        return (receipt, build);
    }

    private (IllusoryBodyAvailability Availability, Installation? Player) FindInstallation()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) ||
            RuntimeInformation.OSArchitecture != Architecture.X64)
            return (IllusoryBodyAvailability.Unsupported, null);
        try
        {
            using var profile = WindowsPathPins.DirectoryChain(ProfileDirectory);
            using var plugin = WindowsPathPins.ProfileChild(PluginDirectory, create: false);
            if (plugin is null || ReadReceipt() is not { } receipt)
                return (IllusoryBodyAvailability.Missing, null);
            // Both pinned builds speak the same v3 handoff. An optional download
            // must not disable a working player or silently switch to Magpie.
            var (registration, build) = receipt;
            if (FindMatchingPackage(build) is null)
                return (IllusoryBodyAvailability.UpdateRequired, null);
            var manifest = ReadIdentityManifest(PluginDirectory, build);
            return (build == Pinned.Current
                ? IllusoryBodyAvailability.Ready
                : IllusoryBodyAvailability.UpgradeAvailable,
                new(registration, build, manifest));
        }
        catch (Exception error) when (IsInstallationError(error))
        {
            return (IllusoryBodyAvailability.UpdateRequired, null);
        }
    }

    private static bool IsInstallationError(Exception error) => error is InvalidDataException or IOException or
        UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or
        DataIsolationException or COMException or Win32Exception;

    public async Task<IllusoryBodyPluginState> ReadAsync()
    {
        var installed = await Task.Run(FindInstallation).ConfigureAwait(false);
        return new(installed.Availability, installed.Player?.Build.PackageVersion,
            await ReadPreferencesAsync().ConfigureAwait(false));
    }

    public async Task<IllusoryBodyPreference?> EnabledAsync(CancellationToken cancellation)
    {
        var value = await ReadPreferencesAsync(cancellation).ConfigureAwait(false);
        if (value.ReadOnly || !value.Preference.Enabled) return null;
        return (await Task.Run(FindInstallation, cancellation).ConfigureAwait(false)).Player is not null
            ? value.Preference : null;
    }

    private async Task<PreferenceRead<IllusoryBodyPreference>> ReadPreferencesAsync(
        CancellationToken cancellation = default)
    {
        try
        {
            return await preferences.LoadAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(new(), UiText.Get("超分插件设置无法读取，已保留原文件。"), ReadOnly: true);
        }
    }

    private SemaphoreLease BeginChange(CancellationToken cancellation = default) =>
        SemaphoreLease.TryEnter(operation, cancellation) ?? throw new AppUpdateException("超分插件正在处理另一项操作。");

    public async Task SaveAsync(IllusoryBodyPreference changes)
    {
        using var change = BeginChange();
        if ((await Task.Run(FindInstallation).ConfigureAwait(false)).Player is null)
            throw new AppUpdateException("请先安装超分插件。");
        await preferences.SaveAsync(changes).ConfigureAwait(false);
    }

    public async Task<bool> InstallAsync(IProgress<AppUpdateTransfer> progress, CancellationToken cancellation)
    {
        using var change = BeginChange(cancellation);
        var installed = await Task.Run(FindInstallation, cancellation).ConfigureAwait(false);
        if (installed.Availability == IllusoryBodyAvailability.Ready) return true;
        if (installed.Availability is not (IllusoryBodyAvailability.Missing or
            IllusoryBodyAvailability.UpdateRequired or IllusoryBodyAvailability.UpgradeAvailable))
            throw new AppUpdateException("当前环境无法安装超分插件。");
        var identityPath = Path.Combine(AppContext.BaseDirectory, "plugins", IllusoryBodyRelease.IdentityArchive);
        if (!File.Exists(identityPath))
            throw new AppUpdateException("当前程序包缺少 Illusory Body 的专用安装组件。");
        using var identity = WindowsFilesystemIdentity.OpenChecked(identityPath);
        if (!HashMatches(await SHA256.HashDataAsync(identity, cancellation).ConfigureAwait(false),
            Pinned.Current.IdentityArchiveSha256))
            throw new AppUpdateException("Illusory Body 安装组件校验失败。");

        var offer = await feed.FindAsync(cancellation).ConfigureAwait(false);
        if (offer is null) return false;
        await Task.Run(() => StageAndInstallAsync(offer, identity.Name, progress, cancellation),
            cancellation).ConfigureAwait(false);
        return true;
    }

    private async Task StageAndInstallAsync(ReleaseAsset offer, string identityArchive,
        IProgress<AppUpdateTransfer> progress, CancellationToken cancellation)
    {
        using var profile = WindowsPathPins.DirectoryChain(ProfileDirectory);
        using var plugin = WindowsPathPins.ProfileChild(PluginDirectory, create: true);
        var work = Path.Combine(PluginDirectory, "install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            using var stage = WindowsPathPins.ProfileChild(work, create: false);
            var archive = Path.Combine(work, "plugin.zip");
            var payload = Path.Combine(work, "payload");
            await using (var stream = new FileStream(archive, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, useAsync: true))
                await feed.CopyAsync(offer, stream, progress, cancellation).ConfigureAwait(false);
            using (var stream = WindowsFilesystemIdentity.OpenChecked(archive))
            {
                if (stream.Length != Pinned.ArchiveBytes ||
                    !HashMatches(await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false),
                        Pinned.Current.ArchiveSha256))
                    throw new InvalidDataException("超分插件包校验失败。");
            }
            progress.Report(new(0, 0));
            ExtractRuntime(archive, payload, cancellation);
            var original = ReadManifest(payload, Pinned.ManifestSha256, Pinned.SourceRevision);
            VerifyFiles(payload, original, IllusoryBodyRelease.Manifest, cancellation);
            ExtractRuntime(identityArchive, payload, cancellation, identityOverlay: true);
            var manifest = ReadIdentityManifest(payload, Pinned.Current);
            VerifyFiles(payload, manifest, IllusoryBodyRelease.Manifest, cancellation);

            (Receipt Registration, Player Build)? previous;
            try
            {
                previous = ReadReceipt();
            }
            catch (Exception error) when (IsInstallationError(error))
            {
                previous = null;
            }
            var registered = FindRegisteredPackage();
            var upgrade = registered is not null && !MatchesPackage(registered, Pinned.Current);
            if (upgrade)
            {
                // Never unregister first. The verified IB installer updates only an older, matching family.
                if (previous?.Build != Pinned.Previous || !MatchesPackage(registered!, Pinned.Previous))
                    throw new AppUpdateException("现有 IB 注册不属于此安装或版本不匹配，已保留原注册。");
                ReadIdentityManifest(PluginDirectory, Pinned.Previous);
            }

            var destination = RuntimePath(Pinned.Current);
            var ownsRuntime = previous?.Build == Pinned.Current && previous.Value.Registration.OwnsRuntime ||
                ((registered is null || upgrade) && !Directory.Exists(destination));
            cancellation.ThrowIfCancellationRequested();
            // Registration belongs to the official setup and is allowed to finish once it starts.
            if (registered is null || upgrade)
                await RegisterOfficialPlayerAsync(payload).ConfigureAwait(false);
            if (FindMatchingPackage(Pinned.Current) is null)
                throw new AppUpdateException("Windows 未注册已下载的 Illusory Body。");
            using var runtime = WindowsPathPins.DirectoryChain(destination);
            try
            {
                VerifyRegisteredRuntime(destination, manifest, CancellationToken.None);
            }
            catch (InvalidDataException) when (registered is not null)
            {
                throw new AppUpdateException("The Order 专用 IB 的运行文件与已下载的发行包不符。");
            }

            var receipt = new Receipt(Pinned.Current.ArchiveSha256, Pinned.Current.IdentityArchiveSha256,
                previous?.Registration.OwnsRegistration == true || registered is null, ownsRuntime);
            File.Move(Path.Combine(payload, IllusoryBodyRelease.Manifest),
                Path.Combine(PluginDirectory, IllusoryBodyRelease.Manifest), overwrite: true);
            var temporaryReceipt = Path.Combine(work, "installed.json");
            File.WriteAllBytes(temporaryReceipt, JsonSerializer.SerializeToUtf8Bytes(receipt));
            File.Move(temporaryReceipt, ReceiptPath, overwrite: true);
        }
        finally
        {
            TryRemoveOwnedTree(work, PluginDirectory);
        }
    }

    private static async Task RegisterOfficialPlayerAsync(string payload)
    {
        using var script = WindowsFilesystemIdentity.OpenChecked(Path.Combine(payload, RegistrationScript));
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(powershell)
        {
            WorkingDirectory = payload,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // The candidate may itself have been started from PowerShell 7.
        // Windows PowerShell must load its own inbox Appx and Utility modules.
        start.Environment["PSModulePath"] = Path.Combine(Path.GetDirectoryName(powershell)!, "Modules");
        foreach (var argument in new[]
        {
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "RemoteSigned",
            "-File",
            script.Name
        })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ??
            throw new IOException("The official Illusory Body setup could not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        _ = await stdout.ConfigureAwait(false);
        _ = await stderr.ConfigureAwait(false);
        // The caller verifies the Windows registration and the installed files after setup.
        if (process.ExitCode != 0)
            throw new AppUpdateException("IB 官方安装程序未完成。请检查 Windows 开发人员模式及 NTFS 磁盘要求。");
    }

    internal static void ExtractRuntime(string archivePath, string destination, CancellationToken cancellation,
        bool identityOverlay = false)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count is < 1 or > 2048) throw new InvalidDataException("超分插件包文件数量无效。");
        Directory.CreateDirectory(destination);
        long remaining = 1024L * 1024 * 1024;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[65536];
        foreach (var entry in archive.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry.FullName is "InstallAndStart.cmd" or "InstallAndStart.ps1") continue;
            const string packagePrefix = "package/";
            if (!entry.FullName.StartsWith(packagePrefix, StringComparison.Ordinal))
                throw new InvalidDataException("超分插件包包含无效文件。");
            var relative = RelativeFile(entry.FullName[packagePrefix.Length..]);
            if (!paths.Add(relative) || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 ||
                entry.Length > remaining)
                throw new InvalidDataException("超分插件包包含无效文件。");
            remaining -= entry.Length;
            var file = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var source = entry.Open();
            using var output = new FileStream(file, identityOverlay ? FileMode.Truncate : FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            long written = 0;
            int read;
            while ((read = source.Read(buffer)) != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                written += read;
                if (written > entry.Length) throw new InvalidDataException("超分插件包文件超出声明大小。");
                output.Write(buffer, 0, read);
            }
            if (written != entry.Length) throw new InvalidDataException("超分插件包文件不完整。");
        }
    }

    private static string RelativeFile(string name)
    {
        var segments = name.Split('/');
        if (name.Length > 240 || segments.Any(segment => segment.Length == 0 || segment != segment.TrimEnd(' ', '.') ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsDeviceName(segment)) ||
            name.Equals("VnUpscaler.Identity.msix", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("超分插件包包含无效文件。");
        return Path.Combine(segments);
    }

    private static bool IsDeviceName(string segment)
    {
        var stem = segment.Split('.', 2)[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            "123456789¹²³".Contains(stem[3]);
    }

    private static Dictionary<string, string> ReadIdentityManifest(string runtime, Player build) =>
        ReadManifest(runtime, build.IdentityManifestSha256, build.IdentityRevision);

    private static Dictionary<string, string> ReadManifest(string runtime, string trustedHash, string sourceRevision)
    {
        using var manifest = WindowsFilesystemIdentity.OpenChecked(Path.Combine(runtime, IllusoryBodyRelease.Manifest));
        if (manifest.Length is < 1 or > 128 * 1024) throw new InvalidDataException("超分插件清单大小无效。");
        var bytes = new byte[(int)manifest.Length];
        manifest.ReadExactly(bytes);
        if (!HashMatches(SHA256.HashData(bytes), trustedHash))
            throw new InvalidDataException("超分插件清单与发行记录不符。");

        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var root = json.RootElement;
        if (root.GetProperty("version").GetInt32() != 1 ||
            root.GetProperty("architecture").GetString() != "Windows x64" ||
            root.GetProperty("desktop_ui").GetString() != "WinUI 3" ||
            root.GetProperty("runtime_isolation").GetString() != "Win32 app isolation" ||
            root.GetProperty("source_commit").GetString() != sourceRevision)
            throw new InvalidDataException("超分插件版本或架构不匹配。");

        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in root.GetProperty("files").EnumerateObject())
        {
            var relative = RelativeFile(file.Name);
            var hash = file.Value.GetString();
            if (!Sha256Hex.IsValid(hash) ||
                relative.Equals(IllusoryBodyRelease.Manifest, StringComparison.OrdinalIgnoreCase) ||
                !files.TryAdd(relative, hash))
                throw new InvalidDataException("超分插件文件清单无效。");
        }
        if (files.Count is < 1 or > 2047 || !files.ContainsKey("VnUpscaler.exe") ||
            !files.ContainsKey("AppxManifest.xml") ||
            !files.ContainsKey(RegistrationScript) || !files.ContainsKey(Path.Combine("ui", "VnUpscaler.WinUI.exe")))
            throw new InvalidDataException("超分插件缺少运行文件。");
        return files;
    }

    private static bool HashMatches(byte[] bytes, string expected) =>
        StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(bytes), expected);

    internal static void VerifyRuntime(string runtime, string trustedHash, CancellationToken cancellation) =>
        VerifyFiles(runtime, ReadManifest(runtime, trustedHash, Pinned.SourceRevision),
            IllusoryBodyRelease.Manifest, cancellation);

    private static void VerifyRegisteredRuntime(string runtime, Dictionary<string, string> manifest,
        CancellationToken cancellation)
    {
        // Register-Player.ps1 copies only these executable/runtime members to the registered root.
        var installed = manifest.Where(pair => pair.Key is "AppxManifest.xml" or "Logo.png" or "VnUpscaler.exe" or
                "resources.pri" or @"Microsoft.UI.Xaml\Assets\map.html" or
                    @"Microsoft.UI.Xaml\Assets\NoiseAsset_256x256_PNG.png" ||
                pair.Key.StartsWith(@"Brand\", StringComparison.Ordinal) ||
            pair.Key.StartsWith(@"ui\", StringComparison.Ordinal) ||
                pair.Key.StartsWith(@"effects\", StringComparison.Ordinal) ||
            pair.Key.StartsWith(@"compiled-effects\", StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        VerifyFiles(runtime, installed, VolumeReceipt, cancellation, "ShellShortcut.path");
    }

    private static void VerifyFiles(string runtime, Dictionary<string, string> files, string exempt,
        CancellationToken cancellation,
        string? additionalMetadata = null)
    {
        var disk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void ReadDirectory(DirectoryInfo directory)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("超分插件目录包含链接。");
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                cancellation.ThrowIfCancellationRequested();
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("超分插件目录包含链接。");
                if (item is DirectoryInfo child)
                {
                    ReadDirectory(child);
                    continue;
                }
                var relative = Path.GetRelativePath(runtime, item.FullName);
                if (relative == exempt || relative == additionalMetadata) continue;
                if (!files.TryGetValue(relative, out var expected) || !disk.Add(relative))
                    throw new InvalidDataException("超分插件目录包含未登记的文件。");
                using var stream = WindowsFilesystemIdentity.OpenChecked(item.FullName);
                if (!HashMatches(SHA256.HashData(stream), expected))
                    throw new InvalidDataException("超分插件文件校验失败。");
            }
        }
        ReadDirectory(new DirectoryInfo(runtime));
        if (disk.Count != files.Count) throw new InvalidDataException("超分插件缺少运行文件。");
    }

    public async Task<bool> UninstallAsync()
    {
        using var change = BeginChange();
        return await Task.Run(async () =>
        {
            using var profile = WindowsPathPins.DirectoryChain(ProfileDirectory);
            using var plugin = WindowsPathPins.ProfileChild(PluginDirectory, create: false);
            if (plugin is null || FindInstallation().Player is not { } installed)
                throw new AppUpdateException("未找到由 The Order 管理的超分插件。");

            var removed = true;
            var receipt = installed.Registration;
            if (receipt.OwnsRegistration)
            {
                var registered = FindMatchingPackage(installed.Build)
                    ?? throw new AppUpdateException("IB 注册已变化，请刷新后重试。");
                var result = await new PackageManager().RemovePackageAsync(registered.Id.FullName,
                    RemovalOptions.PreserveApplicationData);
                if (result.ExtendedErrorCode is not null || FindRegisteredPackage() is not null)
                    throw new AppUpdateException("Windows 未卸载 Illusory Body。请先退出放大后重试。");
                if (receipt.OwnsRuntime)
                {
                    var parent = Path.GetDirectoryName(installed.Runtime)!;
                    using var directory = WindowsPathPins.DirectoryChain(parent);
                    removed = TryRemoveOwnedTree(installed.Runtime, parent);
                }
            }

            var value = await ReadPreferencesAsync().ConfigureAwait(false);
            if (!value.ReadOnly && value.Preference.Enabled)
                await preferences.SaveAsync(value.Preference with { Enabled = false }).ConfigureAwait(false);
            File.Delete(ReceiptPath);
            File.Delete(Path.Combine(PluginDirectory, IllusoryBodyRelease.Manifest));
            return removed;
        }).ConfigureAwait(false);
    }

    private static bool PlainDirectoryTree(DirectoryInfo directory) =>
        (directory.Attributes & FileAttributes.ReparsePoint) == 0 &&
        directory.EnumerateFileSystemInfos().All(item => (item.Attributes & FileAttributes.ReparsePoint) == 0 &&
            (item is not DirectoryInfo child || PlainDirectoryTree(child)));

    private static bool TryRemoveOwnedTree(string directory, string parent)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!string.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)),
            StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            if (!Directory.Exists(full)) return true;
            if (!PlainDirectoryTree(new DirectoryInfo(full))) return false;
            Directory.Delete(full, recursive: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
