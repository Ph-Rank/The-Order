namespace TheOrder.Application;

public sealed record LocalReadingFile(string Path, string Name, string Kind, string InstallationId = "");

public sealed record LocalReadingFiles(ImmutableArray<LocalReadingFile> Guides, ImmutableArray<LocalReadingFile> Notes);

public sealed record ReadingBlock(string Kind, string Text, ImmutableArray<ImmutableArray<string>> Rows = default,
    byte[]? Image = null);

public sealed record ReadingPage(string Label, ImmutableArray<ReadingBlock> Blocks, int ImageWidth = 0,
    int ImageHeight = 0, byte[]? Rgba = null);

public interface ILocalReadingDocument : IDisposable
{
    string Name { get; }
    string Notice { get; }
    int PageCount { get; }

    Task<ReadingPage> PageAsync(int index, CancellationToken cancellation);
}

public interface ILocalDocumentParser
{
    ImmutableArray<ReadingPage> Parse(string extension, byte[] bytes, CancellationToken cancellation);
}

public interface ILocalReadingLibrary
{
    LocalReadingFiles Find(LibraryEntry entry);

    Task<ILocalReadingDocument> OpenAsync(LocalReadingFile file, CancellationToken cancellation);
}

// These integers are persisted in reading positions and shared with the native
// reader. Only Network and Local can be the user's default guide source.
public static class OverlayChannel
{
    public const int Network = 0;
    public const int Local = 1;
    public const int Notes = 2;
    public const int Chat = 3;

    public static bool IsDocument(int channel) => channel is Local or Notes;
}

public sealed record GuideLocalReading(int Channel, ImmutableArray<string> Files, int File, int Page,
    int Pages, ReadingPage? Content, string Notice = "", bool HasNetwork = false, bool HasGuides = false,
    bool HasNotes = false, float Progress = 0, float Zoom = 1);

public sealed record LocalReadingPosition(int Page, float Progress, float Zoom, long At);

public static class LocalDocuments
{
    public static readonly ImmutableArray<string> Extensions = [".txt", ".md", ".pdf", ".doc", ".docx",
        ".rtf", ".png", ".jpg", ".jpeg", ".xls", ".xlsx"];

    public static bool Supports(string path) => Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    internal static void RequireGuide(string path)
    {
        LibraryEntry.ValidateLocalPath(path);
        if (!Supports(path)) throw new InvalidDataException("请选择攻略文档。");
    }
}
