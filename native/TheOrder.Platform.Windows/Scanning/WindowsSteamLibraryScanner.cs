using System.Collections.Immutable;
using System.Text;

namespace TheOrder.Platform.Windows;

// Stay in the selected library. Never follow libraryfolders.vdf or read Steam account files.
public sealed class WindowsSteamLibraryScanner(IFilesystemIdentity identity, BoundedScanner scanner,
    ITitleIndex? titles = null) : ISteamLibraryScanner
{
    private const int MaxManifests = 2000;
    private static readonly ScanLimits PerGame = new(MaxDepth: 3, MaxDirectories: 200, MaxEntries: 4000, MaxCandidates: 20);

    public Task<ScanResult> ScanAsync(PathObservation root, IEnumerable<ExistingInstallation> existing,
        CancellationToken cancellation) => Task.Run(() => ScanLibraryAsync(root, existing, cancellation), cancellation);

    private async Task<ScanResult> ScanLibraryAsync(PathObservation root, IEnumerable<ExistingInstallation> existing,
        CancellationToken cancellation)
    {
        var candidates = ImmutableArray.CreateBuilder<ScanCandidate>();
        var warnings = ImmutableArray.CreateBuilder<string>();
        InstallationSurvey? installed = null;
        int inspected = 0;
        ScanProgress Progress(int count) => new(inspected, inspected, count, root.StoredPath);

        try
        {
            identity.Revalidate(root);
            var appsPath = Path.GetFileName(root.StoredPath.TrimEnd('\\'))
                .Equals("steamapps", StringComparison.OrdinalIgnoreCase)
                ? root.StoredPath
                : Path.Combine(root.StoredPath, "steamapps");
            var apps = Require(appsPath, root);
            var common = Require(Path.Combine(apps.StoredPath, "common"), apps);
            var manifests = Directory.EnumerateFiles(apps.StoredPath, "appmanifest_*.acf")
                .Take(MaxManifests + 1).ToArray();
            if (manifests.Length > MaxManifests)
                throw new InvalidDataException("Steam 清单超过 2000 项，请缩小库范围。");

            foreach (var file in manifests)
            {
                CheckLibrary();
                inspected++;
                try
                {
                    if (!await AddGameAsync(file, apps, common))
                        return new(ScanStatus.Failed, [], Progress(0), warnings.ToImmutable(), "Steam 候选过多，请缩小库范围。");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                    InvalidDataException or DecoderFallbackException)
                {
                    warnings.Add(Path.GetFileName(file) + "：" + e.Message);
                }
            }

            CheckLibrary();
            var status = candidates.Count == 0 ? ScanStatus.NoCandidates : ScanStatus.Completed;
            return new(status, [.. candidates.DistinctBy(c => c.Folder.Identity)], Progress(candidates.Count),
                warnings.ToImmutable(), $"Steam 扫描完成，发现 {candidates.Count} 个候选。");

            void CheckLibrary()
            {
                cancellation.ThrowIfCancellationRequested();
                identity.Revalidate(root);
                identity.Revalidate(apps);
                identity.Revalidate(common);
            }
        }
        catch (OperationCanceledException)
        {
            return new(ScanStatus.Cancelled, [], Progress(0), [], "Steam 扫描已取消。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(ScanStatus.Failed, [], Progress(0), warnings.ToImmutable(), e.Message);
        }

        async Task<bool> AddGameAsync(string file, PathObservation apps, PathObservation common)
        {
            var observed = identity.Inspect(file, false);
            if (!observed.IsValid || observed.Observation!.ViaReparsePoint ||
                !PathObservation.Within(observed.Observation.FinalPath, apps.FinalPath))
                throw new InvalidDataException("清单路径不可读取。");

            // Hold the manifest open until the game directory and file are revalidated.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 1 or > SteamManifest.MaxLength) throw new InvalidDataException("清单过大或为空。");
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
            var (id, folder, name) = SteamManifest.Parse(file, await reader.ReadToEndAsync(cancellation));
            var game = Require(Path.Combine(common.StoredPath, folder), common);
            var catalogMatch = titles is not null && await titles.ContainsReferenceAsync("steam:" + id, cancellation);
            installed ??= new InstallationSurvey(identity, existing, cancellation);
            var scan = scanner.ScanSource(game, installed, PerGame, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (scan.Status == ScanStatus.Failed || scan.IsPartial) warnings.Add(name + "：" + scan.Message);
            identity.Revalidate(game);
            identity.Revalidate(observed.Observation);
            if (candidates.Count + scan.Candidates.Length > ScanLimits.ImportCapacity) return false;

            // A single Steam app can contain several independently selectable launch folders.
            var evidence = "Steam 已安装清单 · " + id + (catalogMatch ? " · 视觉小说目录已收录" : " · 作品类型未确认");
            foreach (var candidate in scan.Candidates)
                candidates.Add(candidate with
                {
                    Name = name,
                    SteamAppId = id,
                    SteamCatalogMatch = catalogMatch,
                    Evidence = evidence
                });
            return true;
        }
    }

    private PathObservation Require(string path, PathObservation parent)
    {
        var value = identity.Inspect(path);
        if (!value.IsValid || value.Observation!.ViaReparsePoint || value.Observation.Identity != parent.Identity &&
            !PathObservation.Within(value.Observation.FinalPath, parent.FinalPath))
            throw new InvalidDataException("Steam 目录越界、是链接或不可读取。");
        return value.Observation;
    }
}
