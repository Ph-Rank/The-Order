using System.Text.Json.Serialization;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Legacy;

// Writable legacy boundary. The Phase 1 reader continues to preserve raw display values.
// Unknown properties are intentionally discarded, exactly as Electron parseBackup does.
public sealed class LegacyLibraryCodec : ILibraryCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { LegacyJson.Utf16 }
    };

    public ImmutableArray<LibraryEntry> Decode(ReadOnlyMemory<byte> document)
    {
        try
        {
            using var json = LegacyLibraryReader.Open(document);
            return new LegacyValidation(canonical: true).Read(json.RootElement);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("旧版书架 JSON 无效。", e);
        }
    }

    public LibraryDocument Inspect(ReadOnlyMemory<byte> document, string exportedAt)
    {
        ImmutableArray<LibraryEntry> entries;
        try
        {
            entries = Decode(document);
        }
        catch (InvalidDataException e)
        {
            return new(LibraryAccess.InvalidInput, [], null, e.Message);
        }
        try
        {
            return new(LibraryAccess.ValidWritable, entries, Encode(entries, exportedAt));
        }
        catch (LibraryWriteLimitException e)
        {
            return new(LibraryAccess.ValidReadOnly, entries, null, e.Message);
        }
    }

    public byte[] Encode(ImmutableArray<LibraryEntry> entries, string exportedAt) =>
        Write(entries.Select(Project), exportedAt, Options);

    private static object Document(string exportedAt, IEnumerable<object> games) =>
        new { format = "kun-gal-manager", version = 1, exportedAt, games };

    internal static int Size(IEnumerable<LibraryEntry> entries, string exportedAt) =>
        JsonSize.Bytes(Document(exportedAt, entries.Select(Project)), Options);

    internal static byte[] Write(IEnumerable<object> games, string exportedAt, JsonSerializerOptions options,
        ImmutableArray<ShelfFolder> folders = default)
    {
        object document = folders.IsDefaultOrEmpty ? Document(exportedAt, games) : new
        {
            format = "kun-gal-manager", version = 1, exportedAt, games,
            nativeFolders = folders.Any(f => f.ParentId != Guid.Empty)
                ? (object)new { version = 2, items = folders }
                : new { version = 1, items = folders.Select(f => new { f.Name, f.GameIds }) }
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, options);
        Check(bytes.Length);
        return bytes;
    }

    internal static int Check(long length)
    {
        if (length is < 0 or > LegacyLibraryReader.MaximumBytes)
            throw new LibraryWriteLimitException();
        return (int)length;
    }

    public string InstallationKey(string path) => LegacyPathIdentity.Create(path);

    public WorkMetadata NormalizeWork(WorkMetadata work)
    {
        // The historical size limit includes a single-entry envelope. Keep that exact
        // budget and the UTF-16 projection, but only parse the caller's metadata.
        const string stamp = "2000-01-01T00:00:00.000Z";
        var sample = new LibraryEntry("validation", "validation", stamp) { Metadata = work };
        var encoded = Encode([sample], stamp);
        try
        {
            using var json = LegacyLibraryReader.Open(encoded);
            var metadata = json.RootElement.GetProperty("games")[0].GetProperty("metadata");
            return new LegacyValidation(canonical: true).Metadata(metadata);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("旧版书架 JSON 无效。", error);
        }
    }

    public bool ProtectsName(LibraryEntry e) => e.NameIsCustom != false || LegacyTitleProtection.HasVersion(e.Name) ||
        e.Metadata is not null && e.Name != e.Metadata.Title;

    public static PersonalPatch ReadPersonalPatch(JsonElement patch)
    {
        var allowed = new HashSet<string>(["name", "status", "personalRating", "favorite", "categories",
            "customTags", "notes", "preferredInstallationId"]);
        if (patch.ValueKind != JsonValueKind.Object || patch.EnumerateObject().Any(p => !allowed.Contains(p.Name)))
            throw new InvalidDataException("修改包含不支持的字段。");
        Change<T> Read<T>(string name) => patch.TryGetProperty(name, out var v)
            ? new(true, v.Deserialize<T>(LegacyJson.Options)!)
            : default;
        return new()
        {
            Name = Read<string>("name"),
            Status = Read<string>("status"),
            Rating = Read<double?>("personalRating"),
            Favorite = Read<bool>("favorite"),
            Categories = Read<ImmutableArray<string>>("categories"),
            Tags = Read<ImmutableArray<string>>("customTags"),
            Notes = Read<string>("notes"),
            PreferredInstallationId = Read<string?>("preferredInstallationId")
        };
    }

    private sealed record Location(string Id, string FolderPath, string? ExecutablePath,
        ImmutableArray<string> Arguments,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorkingDirectory);

    private sealed record Reference(string Source, string Id,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url);

    private sealed record Session(string Id, string StartedAt, string EndedAt, long Seconds,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeSession? Native);

    // Attribute-based wire projections keep optional keys absent (distinct from JSON null),
    // preserve key order for content digests and never traverse presentation-only metadata.
    public static object Project(LibraryEntry entry) => Project(entry, native: false);

    internal static object Project(LibraryEntry e, bool native, object? extras = null) => new Game(
        e.NameIsCustom, e.Id, e.Name, e.Metadata is { } m ? new Work(m.Id, m.Title, m.OriginalTitle, m.Aliases,
            m.TitleEvidence, m.CoverUrl, m.BannerUrl, m.Covers, m.Description, m.ReleaseDate, m.ReleaseDatePrecision,
            m.Developers, m.Tags, m.Ratings, m.Characters,
            m.References.Select(r => new Reference(r.Source, r.Id, r.Url)),
            m.WebUrl, m.ContentRating, m.FetchedAt) : null,
        e.Installations.Select(i => new Location(i.Id, i.Folder, i.Executable, i.Arguments, i.WorkingDirectory)),
        e.PreferredInstallationId, e.Status, e.PersonalRating, e.Favorite, e.Categories, e.CustomTags, e.Notes,
        e.TotalPlaySeconds, e.PlayCount,
        e.Sessions.Select(s => new Session(s.Id, s.StartedAt, s.EndedAt, s.Seconds, native ? s.Native : null)),
        e.AddedAt, e.LastPlayedAt, e.CoverChoice, e.LocalCover,
        e.CoverDisplay.IsSpecified ? JsonSerializer.SerializeToElement(e.CoverDisplay.Mode, Options) : default, extras);

    private sealed record Game(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? NameIsCustom,
        string Id, string Name, Work? Metadata, IEnumerable<Location> Installations, string? PreferredInstallationId,
        string Status, double? PersonalRating, bool Favorite, ImmutableArray<string> Categories,
        ImmutableArray<string> CustomTags,
        string Notes, long TotalPlaySeconds, long PlayCount, IEnumerable<Session> Sessions,
        string AddedAt, string? LastPlayedAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoverChoice? CoverChoice,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalCover? LocalCover,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement NonPortraitCoverDisplay,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? NativeExtras);

    private sealed record Work(string Id, string Title, string OriginalTitle, ImmutableArray<string> Aliases,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableArray<TitleEvidence>? TitleEvidence,
        string? CoverUrl, string? BannerUrl,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableArray<WorkCover>? Covers,
        string Description, string? ReleaseDate, string? ReleaseDatePrecision, ImmutableArray<string> Developers,
        ImmutableArray<string> Tags, ImmutableArray<SourceRating> Ratings, ImmutableArray<WorkCharacter> Characters,
        IEnumerable<Reference> References, string? WebUrl, string? ContentRating, string FetchedAt);
}
