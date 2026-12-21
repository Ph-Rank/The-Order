using TheOrder.Domain;

namespace TheOrder.Infrastructure.Legacy;

// Native persistence retains the user's spelling; the Electron oracle codec still models its
// historical path normalization. Both share the same complete schema validation and limits.
public sealed class NativeLibraryCodec : ILibraryCodec
{
    private readonly LegacyLibraryCodec legacy = new();

    // The writer's last verified generation. Reading backups, previewing imports
    // and normalizing an edit must not displace it. Never keep the library alive.
    private sealed record Verified(string Hash, WeakReference<LibraryEntry[]> Rows, string? WrittenStamp,
        int LegacyBytes, ImmutableArray<ShelfFolder> Folders);

    private Verified? recent;

    // Only an exact canonical write can substitute for validation in the profile.
    // A short stamp may leave too little space for the 24-byte writer timestamp.
    string? ILibraryCodec.PreparedDigest => Volatile.Read(ref recent) is { WrittenStamp.Length: >= 24 } write
        ? write.Hash
        : null;

    public ImmutableArray<LibraryEntry> Decode(ReadOnlyMemory<byte> document) => DecodeContents(document).Entries;

    public LibraryContents DecodeContents(ReadOnlyMemory<byte> document) =>
        ReadChecked(document, Sha256Hex.Bytes(document.Span));

    private void Remember(string hash, LibraryContents contents, string? stamp, int legacyBytes) =>
        Volatile.Write(ref recent, new(hash,
            new(System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsArray(contents.Entries)!),
            stamp, legacyBytes, contents.Folders));

    private LibraryContents ReadChecked(ReadOnlyMemory<byte> document, string? hash = null)
    {
        if (Volatile.Read(ref recent) is { } verified && verified.Hash == hash &&
            verified.Rows.TryGetTarget(out var cached))
            return new(System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(cached), verified.Folders);
        try
        {
            return DecodeCore(document);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or
            OverflowException or ArgumentException)
        {
            throw new InvalidDataException("原生 session JSON 无效。", e);
        }
    }

    public (ImmutableArray<LibraryEntry> Entries,
        byte[] Document) PrepareWrite(ImmutableArray<LibraryEntry> entries, string stamp, bool portable = false,
            ImmutableArray<ShelfFolder> folders = default)
    {
        if (folders.IsDefault) folders = [];
        if (Volatile.Read(ref recent) is not { } last || !last.Rows.TryGetTarget(out var previous)
            || entries.Length > previous.Length)
            return Full();

        // An ordered subset of verified IDs and folders preserves global uniqueness.
        // Inserts, moves, folder edits and drive-relative paths still require a full pass.
        static bool Stable(string? path) => path is null or [_, ':', '\\' or '/', ..];
        var edits = new List<int>();
        int prior = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            var row = entries[i];
            while (prior < previous.Length && previous[prior].Id != row.Id) prior++;
            if (prior == previous.Length) return Full();
            var old = previous[prior++];
            if (row.Installations.Length != old.Installations.Length) return Full();
            for (int j = 0; j < row.Installations.Length; j++)
            {
                var install = row.Installations[j];
                if (install.Folder != old.Installations[j].Folder || !Stable(install.Folder)
                    || !Stable(install.Executable) || !Stable(install.WorkingDirectory))
                    return Full();
            }
            if (!ReferenceEquals(row, old)) edits.Add(i);
        }
        if (edits.Count > entries.Length / 2) return Full();

        // Both legacy and native limits apply before normalization. Identical rows
        // occupy the same number of bytes at any position in the same JSON array.
        // Equal-length subsets cancel out the envelope, commas and indentation.
        int? legacySize = previous.Length == entries.Length && last.WrittenStamp is { } priorStamp
            ? LegacyLibraryCodec.Check((long)last.LegacyBytes - LegacyLibraryCodec
                .Size(edits.Select(i => LegacyProgress(previous[i])), priorStamp)
                + LegacyLibraryCodec.Size(edits.Select(i => LegacyProgress(entries[i])), stamp))
            : null;
        var (bytes, measured) = Render(entries, stamp, folders, legacySize);
        var normalized = entries;
        if (edits.Count > 0)
        {
            var raw = Encode([.. edits.Select(i => entries[i])], stamp);
            var validated = ReadChecked(raw).Entries;
            var builder = entries.ToBuilder();
            for (int i = 0; i < edits.Count; i++) builder[edits[i]] = validated[i];
            NativeSessionCodec.ValidateBindings(builder);
            normalized = builder.MoveToImmutable();
            if (!raw.AsSpan().SequenceEqual(Encode(validated, stamp)))
                return (normalized, EncodeContents(new(normalized, folders), stamp));
        }
        if (!portable) Remember(Sha256Hex.Bytes(bytes), new(normalized, folders), stamp, measured);
        return (normalized, bytes);

        (ImmutableArray<LibraryEntry>, byte[]) Full()
        {
            var raw = EncodeContents(new(entries, folders), stamp);
            var hash = Sha256Hex.Bytes(raw);
            var all = ReadChecked(raw, hash);
            var (canonical, size) = Render(all.Entries, stamp, all.Folders);
            if (!portable && raw.AsSpan().SequenceEqual(canonical))
                Remember(hash, all, stamp, size);
            return (all.Entries, canonical);
        }
    }

    private LibraryContents DecodeCore(ReadOnlyMemory<byte> document, bool readOnly = false)
    {
        JsonDocument input;
        try
        {
            input = LegacyLibraryReader.Open(document);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("旧版书架 JSON 无效。", error);
        }
        using var json = input;
        ImmutableArray<LibraryEntry> entries;
        try
        {
            entries = new LegacyValidation(canonical: true, preservePathSpelling: !readOnly)
                .Read(json.RootElement, validateSessionTotals: false);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("旧版书架 JSON 无效。", error);
        }
        var games = json.RootElement.GetProperty("games");
        var extras = new List<(int Row, NativeExtras Value)>();
        if (!readOnly)
        {
            int index = 0;
            foreach (var game in games.EnumerateArray())
            {
                if (game.TryGetProperty("nativeExtras", out var value))
                    extras.Add((index, NativeExtras.Read(game, value)));
                index++;
            }
        }

        // A future schema takes precedence over cross-record errors. Finish reading
        // every session before checking bindings or attaching the entry extensions.
        int row = -1;
        ImmutableArray<LibraryEntry>.Builder? changed = null;
        foreach (var game in games.EnumerateArray())
        {
            var entry = entries[++row];
            if (entry.Sessions.IsEmpty) continue;
            var restored = NativeSessionCodec.Restore(entry, game, readOnly);
            if (ReferenceEquals(restored, entry)) continue;
            changed ??= entries.ToBuilder();
            changed[row] = restored;
        }
        if (changed is not null && !readOnly) NativeSessionCodec.ValidateBindings(changed);
        foreach (var (position, extra) in extras)
        {
            changed ??= entries.ToBuilder();
            changed[position] = RestoreExtras(changed[position], extra);
        }
        entries = changed?.MoveToImmutable() ?? entries;
        if (readOnly || !json.RootElement.TryGetProperty("nativeFolders", out var layout))
            return new(entries, []);
        if (layout.ValueKind != JsonValueKind.Object || !layout.TryGetProperty("version", out var version)
            || version.GetInt32() is not (1 or 2))
            throw new UnsupportedExtrasSchemaException();
        var layoutData = layout.Deserialize<FolderLayout>(NativeSessionCodec.Options);
        if (layoutData == null || layoutData.Items.IsDefault)
            throw new InvalidDataException("书架文件夹无效。");
        var folders = ImmutableArray.CreateBuilder<ShelfFolder>(layoutData.Items.Length);
        foreach (var entry in layoutData.Items)
        {
            if (entry == null || layoutData.Version == 1 && (entry.Id.HasValue || entry.ParentId.HasValue))
                throw new InvalidDataException("书架文件夹无效。");
            if (layoutData.Version == 2 && (!entry.Id.HasValue || !entry.ParentId.HasValue))
                throw new UnsupportedExtrasSchemaException();
            folders.Add(new(entry.Name, entry.GameIds) { Id = entry.Id ?? Guid.NewGuid(), ParentId = entry.ParentId ?? Guid.Empty });
        }
        var result = folders.MoveToImmutable();
        ShelfFolder.Validate(result, entries);
        return new(entries, result);
    }

    private sealed record FolderLayout(int Version, ImmutableArray<FolderRow> Items);
    private sealed record FolderRow(string Name, ImmutableArray<string> GameIds, Guid? Id = null, Guid? ParentId = null);

    private LibraryEntry RestoreExtras(LibraryEntry entry, NativeExtras extra)
    {
        var restored = entry with
        {
            Installations = extra.RestoreInstallations(entry.Installations),
            Status = extra.ProgressStatus ?? entry.Status,
            ManualPlaytime = extra.ManualPlaytime,
            GuidePaths = extra.GuidePaths,
            MetadataMix = NormalizeMix(extra.MetadataMix),
            MigrationOrigins = extra.MigrationOrigins ?? [],
            CollectionBindings = extra.CollectionBindings,
            RatingAspects = extra.RatingAspects
        };
        restored.ValidateExtensions();
        return restored;
    }

    public LibraryDocument Inspect(ReadOnlyMemory<byte> document, string exportedAt)
    {
        LibraryContents contents;
        var hash = Sha256Hex.Bytes(document.Span);
        try
        {
            contents = ReadChecked(document, hash);
        }
        catch (UnsupportedExtrasSchemaException)
        {
            return new(LibraryAccess.ValidReadOnly, DecodeCore(document, readOnly: true).Entries, null, "当前版本只能读取，不能覆盖未来扩展字段。");
        }
        catch (UnsupportedSessionSchemaException)
        {
            return new(LibraryAccess.ValidReadOnly, DecodeCore(document, readOnly: true).Entries, null,
                "UnsupportedSessionSchema：当前版本只能读取，不能覆盖未来 Session 字段。");
        }
        catch (InvalidDataException e)
        {
            return new(LibraryAccess.InvalidInput, [], null, e.Message);
        }
        try
        {
            var (bytes, measured) = Render(contents.Entries, exportedAt, contents.Folders);
            Remember(hash, contents, document.Span.SequenceEqual(bytes) ? exportedAt : null, measured);
            return new(LibraryAccess.ValidWritable, contents.Entries, bytes) { Folders = contents.Folders };
        }
        catch (LibraryWriteLimitException e)
        {
            return new(LibraryAccess.ValidReadOnly, contents.Entries, null, e.Message) { Folders = contents.Folders };
        }
    }

    public byte[] Encode(ImmutableArray<LibraryEntry> entries, string exportedAt) =>
        Render(entries, exportedAt, []).Document;

    public byte[] EncodeContents(LibraryContents contents, string exportedAt) =>
        Render(contents.Entries, exportedAt, contents.Folders).Document;

    private (byte[] Document, int LegacyBytes) Render(ImmutableArray<LibraryEntry> entries,
        string exportedAt, ImmutableArray<ShelfFolder> folders, int? legacySize = null)
    {
        ShelfFolder.Validate(folders, entries);
        if (entries.Any(e => !GameProgress.Valid(e.Status)))
            throw new InvalidDataException("游玩状态无效。");
        // Old clients recognize the legacy fallback but stop at unknown extras in read-only mode.
        // Do not place an unknown enum into the legacy JSON and risk treating the library as corrupt.
        if (folders.IsEmpty && !entries.Any(e => NativeExtras.NeededFor(e) || e.Sessions.Any(s => s.Native is not null)))
        {
            var document = legacy.Encode(entries, exportedAt);
            return (document, document.Length);
        }
        // Both the indented legacy projection and the extended document must fit the write limit.
        legacySize ??= LegacyLibraryCodec.Check(LegacyLibraryCodec.Size(entries.Select(LegacyProgress), exportedAt));
        var documentWithExtras = LegacyLibraryCodec.Write(entries.Select(ProjectGame), exportedAt,
            NativeSessionCodec.Options, folders);
        return (documentWithExtras, legacySize.Value);
    }

    private object ProjectGame(LibraryEntry entry)
    {
        entry.ValidateExtensions();
        var extras = NativeExtras.NeededFor(entry)
            ? NativeExtras.From(entry, NormalizeMix(entry.MetadataMix))
            : null;
        NativeSessionCodec.ValidateForWrite(entry);
        return LegacyLibraryCodec.Project(LegacyProgress(entry), native: true, extras);
    }

    public string InstallationKey(string path) => legacy.InstallationKey(path);
    public bool ProtectsName(LibraryEntry entry) => legacy.ProtectsName(entry);
    public WorkMetadata NormalizeWork(WorkMetadata work) => legacy.NormalizeWork(work);

    // Mixes and their source records are immutable. A changed layer creates a new key.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<MetadataMix, MetadataMix> mixes = new();

    private MetadataMix? NormalizeMix(MetadataMix? value) => value is null ? null : mixes.GetValue(value, Normalize);

    private MetadataMix Normalize(MetadataMix mix)
    {
        if (mix.Layers.IsDefault || mix.Layers.Any(x => x is null || x.Work is null))
            throw new InvalidDataException("资料源配置无效。");
        var canonical = mix with
        {
            Base = mix.Base is null ? null : legacy.NormalizeWork(mix.Base),
            Layers = [.. mix.Layers.Select(x => x with { Work = legacy.NormalizeWork(x.Work) })]
        };
        return MetadataMix.SameSources(canonical, mix) ? mix : canonical;
    }

    private static LibraryEntry LegacyProgress(LibraryEntry e) => e.Status == "wish"
        ? e with { Status = "planned" }
        : e;
}
