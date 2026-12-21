using TheOrder.Domain;

namespace TheOrder.Infrastructure.Legacy;

public enum LibraryReadStatus { Loaded, ConfigurationError, MissingFile, InvalidData, ReadError }

public sealed record LibraryReadResult(LibraryReadStatus Status, ImmutableArray<LibraryEntry> Entries, string? Error)
{
    public bool IsSuccess => Status == LibraryReadStatus.Loaded;

    public static LibraryReadResult Failure(LibraryReadStatus status, string message) => new(status, [], message);
}

public static class LegacyLibraryReader
{
    public const int MaximumBytes = 32 * 1024 * 1024;

    public static async Task<LibraryReadResult> LoadAsync(Func<FileStream> open,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Open and parse on a worker; large JSON must not block the XAML dispatcher.
            return await Task.Run(async () =>
            {
                using var stream = open();
                var length = stream.Length;
                if (length > MaximumBytes) throw new InvalidDataException("书架文件超过 32 MiB。未读取为游戏库。");
                var bytes = new byte[(int)length];
                await stream.ReadExactlyAsync(bytes, cancellationToken);
                if (stream.ReadByte() != -1) throw new IOException("读取过程中书架文件已变化。");
                cancellationToken.ThrowIfCancellationRequested();
                return new LibraryReadResult(LibraryReadStatus.Loaded, Parse(bytes, cancellationToken), null);
            }, cancellationToken);
        }
        catch (DataIsolationException ex)
        {
            return LibraryReadResult.Failure(LibraryReadStatus.ConfigurationError, ex.Message);
        }
        catch (FileNotFoundException)
        {
            return LibraryReadResult.Failure(LibraryReadStatus.MissingFile, "指定合成资料目录中没有 library.json。未创建空库。");
        }
        catch (DirectoryNotFoundException)
        {
            return LibraryReadResult.Failure(LibraryReadStatus.MissingFile, "指定的合成资料目录不存在。");
        }
        catch (JsonException)
        {
            return LibraryReadResult.Failure(LibraryReadStatus.InvalidData, "JSON 已损坏、截断或结构不正确。原文件未修改，请检查合成资料。");
        }
        catch (InvalidDataException ex)
        {
            return LibraryReadResult.Failure(LibraryReadStatus.InvalidData, ex.Message);
        }
        catch (UnauthorizedAccessException)
        {
            return LibraryReadResult.Failure(LibraryReadStatus.ReadError, "没有读取合成资料的权限。原文件未修改。");
        }
        catch (IOException)
        {
            return LibraryReadResult.Failure(LibraryReadStatus.ReadError, "无法读取合成资料，文件可能正在被写入。原文件未修改。");
        }
    }

    public static ImmutableArray<LibraryEntry> Parse(ReadOnlyMemory<byte> utf8,
        CancellationToken cancellationToken = default)
    {
        using var document = Open(utf8);
        return new LegacyValidation().Read(document.RootElement, cancellationToken);
    }

    internal static JsonDocument Open(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > MaximumBytes) throw new InvalidDataException("书架文件超过 32 MiB。");
        return JsonDocument.Parse(utf8, new() { MaxDepth = 64 });
    }
}
