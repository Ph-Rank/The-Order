using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using TheOrder.Domain;

namespace TheOrder.Platform.Windows;

// Only bounded metadata from installations explicitly present in an immutable entry snapshot.
// The shared identity adapter supplies physical identity; no executable is launched or loaded.
public sealed class WindowsRecognitionEvidence(ILocalEvidenceParser parser) : IRecognitionEvidenceReader
{
    public Task<LocalEvidenceSnapshot> ReadAsync(LibraryEntry entry, bool includePe, CancellationToken cancellation)
        => Task.Run(() => new EvidenceScan(parser, cancellation).Read(entry, includePe), cancellation);
}

// Never share a byte budget, directory listing or fingerprint between two entries.
file sealed class EvidenceScan(ILocalEvidenceParser parser, CancellationToken cancellation)
{
    private readonly WindowsFilesystemIdentity filesystem = new();
    private readonly WindowsScanFilesystem directories = new();
    private readonly List<LocalTitleEvidence> titles = [];
    private readonly List<ReferenceEvidence> references = [];
    private readonly List<string> companies = [];
    private readonly List<string> warnings = [];
    private readonly List<string> observations = [];
    private readonly List<PathObservation> roots = [];
    private readonly List<string> peHashes = [];
    private long remaining = 8 * 1024 * 1024;
    private string? preferredFolder;
    private List<DirectoryItem>? preferredFiles;

    public LocalEvidenceSnapshot Read(LibraryEntry entry, bool includePe)
    {
        var installations = entry.Installations.OrderByDescending(i => i.Id == entry.PreferredInstallationId)
            .Take(100).ToArray();
        var preferred = installations.FirstOrDefault();
        preferredFolder = preferred?.Folder;

        foreach (var installation in installations) ReadInstallation(installation);
        if (entry.Name.Length > 0 && !titles.Any(title => title.Source == "folder" && title.Value == entry.Name))
            titles.Add(new(entry.Name, "custom-name"));

        // Only the preferred installation supplies programs, archives and detailed documents.
        if (preferred != null && roots.FirstOrDefault(root => root.StoredPath == preferred.Folder) is { } selected)
        {
            var entries = Enumerate(selected, selected.StoredPath, 512).Where(RegularFile).ToArray();
            ReadPrograms(selected, entries, preferred.Executable, includePe);
            ReadArchivesAndSteam(selected, entries);
            ReadDocuments(selected);
        }
        return Snapshot(entry, includePe);
    }

    private static bool Match(string value, string pattern) =>
        Regex.IsMatch(value, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool RegularFile(DirectoryItem item) => !item.IsDirectory && !item.IsReparsePoint;

    private void ReadInstallation(Installation installation)
    {
        cancellation.ThrowIfCancellationRequested();
        string folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(installation.Folder));
        if (folder.Length > 0) titles.Add(new(folder, "folder"));
        var result = filesystem.Inspect(installation.Folder);
        if (!result.IsValid)
        {
            observations.Add(installation.Folder + "|unavailable|" + result.Status);
            return;
        }
        var root = result.Observation!;
        if (directories.IsForbiddenRoot(root))
        {
            warnings.Add(UiText.Get("已拒绝从系统根目录收集线索。"));
            return;
        }
        if (roots.Any(r => r.Identity == root.Identity)) return;
        roots.Add(root);
        Observe(root);
        ReadFile(root, Path.Combine(installation.Folder, ".PotatoVN", "meta.json"), "sidecar",
            1024 * 1024, 1024 * 1024);
        ReadFile(root, Path.Combine(installation.Folder, "steam_appid.txt"), "steam", 128, 128);
        foreach (var readme in Enumerate(root, root.StoredPath, 512).Where(e => RegularFile(e) &&
            Match(e.Name, @"^(?:readme|read me|说明|必读|开始前请读|汉化说明|游戏说明|遊戲說明)[^\\/]*\.txt$")).Take(3))
            ReadFile(root, readme.Path, "readme-heading", 64 * 1024, 64 * 1024);
    }

    private void ReadPrograms(PathObservation selected, DirectoryItem[] entries, string? preferred, bool includePe)
    {
        var executables = new List<string>();
        if (preferred is { } chosen) executables.Add(chosen);
        executables.AddRange(entries.Where(e => Match(e.Name, @"\.exe$")).Select(e => e.Path));
        foreach (string path in executables.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => parser.IsUsefulExecutable(Path.GetFileName(p))).Take(5))
        {
            var check = filesystem.Inspect(path, false);
            if (!check.IsValid || check.Observation is not { } file || !Inside(file, selected))
                continue;
            Observe(file);
            int titlesBefore = titles.Count;
            var name = Path.GetFileNameWithoutExtension(path);
            if (parser.IsUsefulTitle(name)) titles.Add(new(name, "executable-name"));
            if (!includePe) continue;
            cancellation.ThrowIfCancellationRequested();
            try
            {
                using var lease = new WindowsPathPins();
                lease.HoldInspection(selected, file);
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                filesystem.Revalidate(selected);
                filesystem.Revalidate(file);
                var parsed = parser.ReadExecutable(stream, Path.GetFileName(path), cancellation);
                filesystem.Revalidate(selected);
                filesystem.Revalidate(file);
                Observe(file);
                observations.Add(path + "|pe|" + parsed.EvidenceDigest);
                if (parsed.RejectExecutable)
                {
                    titles.RemoveRange(titlesBefore, titles.Count - titlesBefore);
                    observations.Add(path + "|helper");
                    continue;
                }
                Add(parsed.Evidence);
                if (parsed.Fingerprint.Length > 0) peHashes.Add(parsed.Fingerprint);
                if (string.Equals(path, preferred, StringComparison.OrdinalIgnoreCase) &&
                    parsed.Evidence.Titles.Any(t => t.Source is "product-name" or "file-description"))
                    includePe = false;
            }
            // A malformed version resource only removes this executable's PE evidence; it must
            // not fail recognition of the whole entry.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
                InvalidDataException)
            {
                observations.Add(path + "|pe-unavailable");
                warnings.Add(UiText.Get("部分程序版本资料无法安全读取。"));
            }
        }
    }

    private void ReadArchivesAndSteam(PathObservation selected, DirectoryItem[] entries)
    {
        foreach (var file in entries.Where(e => Match(e.Name, @"\.(ain|pfs|ypf)$") &&
            !Match(e.Name, @"backup|beifen|\.bak|\.old")).Take(5))
        {
            string name = Path.GetFileNameWithoutExtension(file.Name);
            if (parser.IsUsefulTitle(name)) titles.Add(new(name, "archive-name"));
        }
        foreach (var file in entries
            .Where(e =>
                Match(e.Name,
                    @"^(steam_emu\.ini|steam_api(?:64)?\.ini|steamconfig\.ini|steam\.ini|smartsteamemu\.ini|coldclientloader\.ini|steam_appid\.txt)$")))
            ReadFile(selected, file.Path, "steam", 128 * 1024, 128 * 1024);
        foreach (string name in new[] { "configs.app.ini", "steam_appid.txt" })
            ReadFile(selected, Path.Combine(selected.StoredPath, "steam_settings", name), "steam",
                128 * 1024, 128 * 1024);
    }

    private void ReadDocuments(PathObservation selected)
    {
        int documents = 0;
        foreach (string directory in new[] { "", "manual", "help", "StartData" })
            foreach (var file in Enumerate(selected, Path.Combine(selected.StoredPath, directory), 128))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!RegularFile(file)) continue;
                bool config = (directory.Length == 0 || directory == "StartData") &&
                    Match(file.Name, @"^(start|game|gameconfig|gameexe)\.ini$");
                bool document = Match(file.Name,
                    @"^(read[ _-]?me(?:[-_ ](?:ja|jp|zh|en))?|manual|お読みください|お読み下さい|はじめにお読みください|説明書|游戏说明|遊戲說明)\.(html?|txt)$")
                    || (directory.Equals("manual", StringComparison.OrdinalIgnoreCase) || directory == "help") &&
                        Match(file.Name, @"^index\.html?$");
                if ((!config && !document) || documents >= 8) continue;
                documents++;
                ReadFile(selected, file.Path, config ? "config" : "manual", 128 * 1024, 32 * 1024);
            }
    }

    private void Add(ParsedLocalEvidence parsed)
    {
        titles.AddRange(parsed.Titles);
        references.AddRange(parsed.References);
        companies.AddRange(parsed.Companies);
        warnings.AddRange(parsed.Warnings);
    }

    private LocalEvidenceSnapshot Snapshot(LibraryEntry entry, bool includePe)
    {
        cancellation.ThrowIfCancellationRequested();
        // Compose a stable effective input before the aggregate 40-title boundary. Keep source
        // precedence explicit; enumeration order within a source must never decide a chapter veto.
        var effectiveTitles = titles.OrderBy(t => t.Source switch
        {
            "folder" => 0,
            "sidecar" => 1,
            "readme-heading" => 2,
            "custom-name" => 3,
            "product-name" => 4,
            "file-description" => 5,
            "executable-name" => 6,
            "archive-name" => 7,
            _ => 8
        })
            .ThenBy(t => t.Source, StringComparer.Ordinal).ThenBy(t => t.Value, StringComparer.Ordinal)
            .Take(RecognitionEvidence.MaxTitles).ToImmutableArray();
        var evidence = new RecognitionEvidence(effectiveTitles, [.. references.Distinct()
            .Take(RecognitionEvidence.MaxReferences)], [.. companies.Distinct(StringComparer.Ordinal).Take(16)],
            [.. warnings.Distinct(StringComparer.Ordinal)], [.. peHashes], entry.Installations
                .Any(i => Match(i.Folder, @"(?:^|[\\/])(?:汉化补丁|补丁|patches|_patch|backup|beifen)(?:[\\/]|$)")), []);
        // Bind freshness to the exact bounded input as well as the physical/raw observations.
        // The legacy raw PE hashes are provenance only, not consumed by ranking or veto.
        observations.Add("effective|" + JsonSerializer.Serialize(new
        {
            evidence.Titles,
            evidence.References,
            evidence.Companies,
            evidence.AuxiliaryDirectory
        }));
        return new(evidence, [.. roots], [.. observations], RecognitionFingerprint.Evidence(observations))
        {
            IncludePe = includePe
        };
    }

    private static bool Inside(PathObservation child, PathObservation root) =>
        PathObservation.Within(child.FinalPath, root.FinalPath)
        && !child.ReparsePaths.Except(root.ReparsePaths, StringComparer.OrdinalIgnoreCase).Any();

    private void Observe(PathObservation path) => observations.Add(JsonSerializer.Serialize(new
    {
        path.StoredPath,
        path.FinalPath,
        path.Identity,
        path.IsDirectory,
        path.ReparsePaths
    }));

    private void ReadFile(PathObservation root, string path, string kind, int maximum, int prefix)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            var result = filesystem.Inspect(path, false);
            if (!result.IsValid)
            {
                observations.Add(path + "|unavailable|" + result.Status);
                return;
            }
            var file = result.Observation!;
            if (!Inside(file, root)) throw new InvalidDataException();
            using var lease = new WindowsPathPins();
            lease.HoldInspection(root, file);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.SequentialScan);
            filesystem.Revalidate(root);
            filesystem.Revalidate(file);
            Observe(file);
            if (stream.Length > maximum || remaining < Math.Min(stream.Length, prefix))
            {
                observations.Add(path + "|oversize");
                warnings.Add(UiText.Get("已跳过超过大小或本次读取总量限制的线索文件。"));
                return;
            }
            int length = (int)Math.Min(stream.Length, prefix);
            long size = stream.Length;
            var bytes = new byte[length];
            int read = 0;
            while (read < length)
            {
                cancellation.ThrowIfCancellationRequested();
                int n = stream.Read(bytes, read, length - read);
                if (n == 0) throw new IOException();
                read += n;
            }
            remaining -= read;
            cancellation.ThrowIfCancellationRequested();
            filesystem.Revalidate(root);
            filesystem.Revalidate(file);
            observations.Add(path + "|" + size.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "|" + Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Add(parser.Parse(kind, Path.GetFileName(path), bytes, size > length));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException)
        {
            observations.Add(path + "|unsafe");
            warnings.Add(UiText.Get("部分本地线索无法安全读取，已保留其他可用证据。"));
        }
    }

    private DirectoryItem[] Enumerate(PathObservation root, string path, int limit)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            // The preferred root feeds readme, executable and document passes. Keep the
            // filesystem order until each pass has applied its own limit. The v3
            // fingerprint records every pass even when their listing is shared.
            var primary = path == root.StoredPath && path == preferredFolder;
            var directory = root;
            if (path != root.StoredPath)
            {
                var result = filesystem.Inspect(path);
                if (!result.IsValid)
                {
                    observations.Add(path + "|unavailable|" + result.Status);
                    return [];
                }
                directory = result.Observation!;
                if (directory.Identity != root.Identity && !Inside(directory, root)) return [];
            }
            var items = primary ? preferredFiles : null;
            if (items is null)
            {
                items = [];
                foreach (var item in directories.Enumerate(directory, root))
                {
                    cancellation.ThrowIfCancellationRequested();
                    items.Add(item);
                    if (items.Count > limit) break;
                }
                if (primary) preferredFiles = items;
            }
            if (items.Count > limit) warnings.Add(UiText.Get("目录项目较多，只检查了有界范围内的文件名。"));
            var ordered = items.Take(limit).OrderBy(i => i.Name, StringComparer.Ordinal).ToArray();
            Observe(directory);
            observations.Add(path + "|entries|" + Convert
                .ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(ordered))));
            return ordered;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            observations.Add(path + "|unsafe");
            warnings.Add(UiText.Get("部分线索目录无法安全读取。"));
            return [];
        }
    }
}
