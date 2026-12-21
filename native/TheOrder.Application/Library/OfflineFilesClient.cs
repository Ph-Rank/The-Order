namespace TheOrder.Application;

public sealed record InstallationInput(Installation Value, bool Preferred);

public sealed record InstallationRow(Installation Installation, PreflightStatus Status, string StatusText,
    bool Preferred)
{
    public string PreferredText => Preferred ? UiText.Get("默认从此文件夹启动") : "";

    public override string ToString() => $"{Installation.Folder} · {StatusText} · {PreferredText}";
}

public sealed record InstallationView(GameDetails Details, ImmutableArray<InstallationRow> Rows);

public interface IOfflineFilesClient
{
    Task<ScanResult> ScanAsync(string root, IProgress<ScanProgress>? progress, CancellationToken cancellation);

    Task<ClientResult> ImportAsync(ImmutableArray<ScanCandidate> candidates, CancellationToken cancellation);

    Task<InstallationView> InstallationsAsync(string id, CancellationToken cancellation);

    Task<ClientResult> SaveAsync(GameDetails details, InstallationInput input, CancellationToken cancellation);

    Task<ClientResult> RemoveAsync(GameDetails details, string id, CancellationToken cancellation);

    Task<ClientResult> PreferAsync(GameDetails details, string id, CancellationToken cancellation);

    Task<ClientResult> CoverAsync(GameDetails details, string? path, CancellationToken cancellation);
}

public sealed class OfflineFilesClient(OfflineLibraryClient client, IFilesystemIdentity identity,
    BoundedScanner scanner, IRasterCodec raster) : IOfflineFilesClient
{
    public async Task<ClientResult> CoverAsync(GameDetails details, string? path, CancellationToken cancellation)
    {
        try
        {
            var library = client.Required();
            var cover = path is null
                ? null
                : await raster.NormalizePhotoAsync(path, cancellation).ConfigureAwait(false);
            return ClientResult.FromCommit(await library.SaveLocalCoverAsync(details, cover,
                cancellation).ConfigureAwait(false));
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return new(ClientOutcome.ValidationFailure, UiText.Get("无法解码此图片，原封面保持不变。"));
        }
        catch (Exception e) when (ClientResult.WriteFailure(e) is { } failure)
        {
            return failure;
        }
    }

    public Task<ScanResult> ScanAsync(string root, IProgress<ScanProgress>? progress, CancellationToken cancellation)
        => scanner.ScanAsync(root, TransactionalLibrary.Existing(client.Required().Snapshot.Entries),
            progress: progress, cancellation: cancellation);

    public async Task<InstallationView> InstallationsAsync(string id, CancellationToken cancellation)
    {
        var details = await client.DetailsAsync(id, cancellation).ConfigureAwait(false);
        return await Task.Run(() => new InstallationView(details, [.. details.Entry.Installations.Select(i =>
        {
            cancellation.ThrowIfCancellationRequested();
            var probe = identity.Inspect(i.Folder);
            var status = probe.IsValid && probe.Observation!.ViaReparsePoint
                ? UiText.Get("目录别名 · 可用")
                : probe.Status switch
            {
                PreflightStatus.Valid => UiText.Get("可用"),
                PreflightStatus.NotFound or PreflightStatus.BrokenLink => UiText.Get("路径不可用，记录保留"),
                PreflightStatus.AccessDenied => UiText.Get("无权访问，记录保留"),
                _ => UiText.Get("无法确认，记录保留")
            };
            return new InstallationRow(i, probe.Status, status, details.Entry.PreferredInstallationId == i.Id);
        })]), cancellation).ConfigureAwait(false);
    }

    public async Task<ClientResult> ImportAsync(ImmutableArray<ScanCandidate> candidates,
        CancellationToken cancellation)
    {
        try
        {
            var library = client.Required();
            var prepared = await Task.Run(() => candidates.Select(c =>
            {
                cancellation.ThrowIfCancellationRequested();
                identity.Revalidate(c.Folder, reviewedCandidate: true);
                if (c.Executables.Length is < 1 or > 200)
                    throw new InvalidDataException(UiText.Get("候选必须含有 1 至 200 个游戏 exe 或启动脚本（cmd、bat）。"));
                var executables = c.Executables.Select(p =>
                {
                    var probe = identity.Inspect(p, false);
                    if (!probe.IsValid)
                    {
                        identity.Revalidate(c.Folder, reviewedCandidate: true);
                        throw new InvalidDataException(probe.Message);
                    }
                    return probe.Observation!;
                }).ToImmutableArray();
                // Recognition excludes installers and does not enumerate every nested launcher.
                // Let the first launch action inspect all exe/cmd/bat files before making a choice.
                return new LocalImportItem(c.Name,
                    Prepare(new Installation(Guid.NewGuid().ToString(), c.Folder.StoredPath, null, [])
                    {
                        SteamAppId = c.SteamAppId,
                        Compatibility = new() { Auxiliaries = new() }
                    }, cancellation, c.Folder), executables);
            }).ToImmutableArray(), cancellation).ConfigureAwait(false);
            var result = await library.ImportLocalAsync(prepared, identity, cancellation).ConfigureAwait(false);
            var presented = ClientResult.FromCommit(result);
            var (added, skipped) = result.Value;
            return presented with
            {
                Message = UiText.Format($"{presented.Message} 新增 {added.Length} 个，重复跳过 {skipped} 个。"),
                ImportedGameIds = added
            };
        }
        catch (Exception e) when (ClientResult.WriteFailure(e) is { } failure)
        {
            return failure;
        }
    }

    public async Task<ClientResult> SaveAsync(GameDetails details, InstallationInput input,
        CancellationToken cancellation)
    {
        try
        {
            var library = client.Required();
            var prepared = await Task.Run(() => Prepare(input.Value, cancellation), cancellation).ConfigureAwait(false);
            return ClientResult.FromCommit(await library.SaveInstallationAsync(details, prepared,
                input.Preferred, identity, cancellation).ConfigureAwait(false));
        }
        catch (Exception e) when (ClientResult.WriteFailure(e) is { } failure)
        {
            return failure;
        }
    }

    public Task<ClientResult> RemoveAsync(GameDetails details, string id, CancellationToken cancellation)
        => client.CommitAsync(store => store.RemoveInstallationAsync(details, id, cancellation));

    public Task<ClientResult> PreferAsync(GameDetails details, string id, CancellationToken cancellation)
        => client.CommitAsync(store => store.PreferInstallationAsync(details, id, cancellation));

    private PreparedInstallation Prepare(Installation input, CancellationToken cancellation,
        PathObservation? reviewedCandidate = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var folder = identity.Inspect(input.Folder);
        if (reviewedCandidate is not null && !folder.Matches(reviewedCandidate))
            throw new CandidateStaleException();
        if (!folder.IsValid) throw new InvalidDataException(folder.Message);
        PathObservation? executable = null, working = null;
        if (!string.IsNullOrEmpty(input.Executable))
        {
            var probe = identity.Inspect(input.Executable, false);
            if (!probe.IsValid || !LaunchSelection.ValidExecutable(folder.Observation!, probe.Observation!))
                throw new InvalidDataException(UiText.Get("启动文件必须是安装目录内的有效 exe、cmd 或 bat；保存时不会执行该文件。"));
            executable = probe.Observation;
        }
        if (!string.IsNullOrEmpty(input.WorkingDirectory))
        {
            var probe = identity.Inspect(input.WorkingDirectory);
            if (!probe.IsValid || !LaunchSelection.ValidWorkingDirectory(folder.Observation!, probe.Observation!))
                throw new InvalidDataException(UiText.Get("工作目录必须位于安装目录内且可读取。"));
            working = probe.Observation;
        }
        if (!LaunchSelection.ValidArguments(input.Arguments))
            throw new InvalidDataException(UiText.Get("参数须为不超过 100 项的字符串数组，每项最多 8192 字符。"));
        if (input.SaveFolder is not null && !identity.Inspect(input.SaveFolder).IsValid)
            throw new InvalidDataException("存档目录不可读取，请重新选择；不会创建或搬动存档。");
        foreach (var tool in new[]
        {
            input.Compatibility?.LocaleEmulator,
            input.Compatibility?.ScalingTool
        }.Where(p => p is not null))
            if (!identity.Inspect(tool!, false).IsValid)
                throw new InvalidDataException("启动辅助工具不可读取，请重新选择。");
        return new(input with
        {
            Executable = executable?.StoredPath,
            WorkingDirectory = working?.StoredPath
        }, folder.Observation!, executable, working, reviewedCandidate);
    }
}
