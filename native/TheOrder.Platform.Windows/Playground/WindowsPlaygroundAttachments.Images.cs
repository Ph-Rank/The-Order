using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using global::Windows.Foundation;
using global::Windows.Graphics.Imaging;
using global::Windows.Storage.Streams;
using TheOrder.Application.Playground;

namespace TheOrder.Platform.Windows;

public sealed partial class WindowsPlaygroundAttachments
{
    private static async Task<PlaygroundAttachment> ReadImageAsync(string name, byte[] bytes,
        CancellationToken cancellation)
    {
        string? format;
        try
        {
            format = WindowsRasterCodec.ValidateStaticContainer(bytes);
        }
        catch (InvalidDataException error)
        {
            throw new AttachmentRejectedException(error.Message);
        }
        if (format is null) Reject("图片内容必须是静态 PNG、JPEG 或 WebP；不能通过重命名发送 SVG、动画或其他格式。");
        using var source = new InMemoryRandomAccessStream();
        await source.WriteAsync(bytes.AsBuffer()).AsTask(cancellation).ConfigureAwait(false);
        source.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(source).AsTask(cancellation).ConfigureAwait(false);
        if (decoder.PixelWidth < 1 || decoder.PixelHeight < 1 ||
            (ulong)decoder.PixelWidth * decoder.PixelHeight > 20_000_000 || decoder.FrameCount != 1)
            Reject("仅支持 2000 万像素以内的静态图片；不读取动画或空图片。");
        double scale = Math.Min(1, Math.Min(4096d / Math.Max(decoder.PixelWidth, decoder.PixelHeight),
            Math.Sqrt(6_000_000d / ((double)decoder.PixelWidth * decoder.PixelHeight))));
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Max(1, (uint)Math.Floor(decoder.PixelWidth * scale)),
            ScaledHeight = Math.Max(1, (uint)Math.Floor(decoder.PixelHeight * scale)),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)
            .AsTask(cancellation).ConfigureAwait(false);
        if (bitmap.PixelWidth < 1 || bitmap.PixelHeight < 1 || Math.Max(bitmap.PixelWidth, bitmap.PixelHeight) > 4096
            || (long)bitmap.PixelWidth * bitmap.PixelHeight > 6_000_000)
            Reject("图片缩放后的尺寸超出安全范围。");
        cancellation.ThrowIfCancellationRequested();

        // Encode decoded pixels into a fresh image. No source EXIF, GPS, comments,
        // profiles, thumbnails or filesystem metadata are copied to this snapshot.
        bool jpeg = format == "jpeg" || format == "webp" && decoder.BitmapAlphaMode == BitmapAlphaMode.Ignore;
        using var output = new InMemoryRandomAccessStream();
        var encoder = await CreateEncoderAsync(output, jpeg ? .88f : null, cancellation).ConfigureAwait(false);
        encoder.SetSoftwareBitmap(bitmap);
        return await SnapshotAsync(encoder, output, new(name, "")
        {
            MediaType = jpeg ? "image/jpeg" : "image/png",
            ImageWidth = bitmap.PixelWidth,
            ImageHeight = bitmap.PixelHeight
        }, cancellation).ConfigureAwait(false);
    }

    internal static async Task<PlaygroundAttachment> EncodeGameFrameAsync(byte[] rgba, int width,
        int height, CancellationToken cancellation)
    {
        using var output = new InMemoryRandomAccessStream();
        var encoder = await CreateEncoderAsync(output, .92f, cancellation).ConfigureAwait(false);
        encoder.SetPixelData(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, rgba);
        return await SnapshotAsync(encoder, output, new("当前游戏画面.jpg", "")
        {
            IsGameFrame = true,
            MediaType = "image/jpeg",
            ImageWidth = width,
            ImageHeight = height
        }, cancellation).ConfigureAwait(false);
    }

    private static Task<BitmapEncoder> CreateEncoderAsync(IRandomAccessStream output, float? jpegQuality,
        CancellationToken cancellation) =>
        jpegQuality is { } quality
            ? BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output,
                new BitmapPropertySet { ["ImageQuality"] = new(quality, PropertyType.Single) }).AsTask(cancellation)
            : BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output).AsTask(cancellation);

    private static async Task<PlaygroundAttachment> SnapshotAsync(BitmapEncoder encoder,
        InMemoryRandomAccessStream output,
        PlaygroundAttachment attachment, CancellationToken cancellation)
    {
        encoder.IsThumbnailGenerated = false;
        await encoder.FlushAsync().AsTask(cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (output.Size is < 1 or > PlaygroundAttachmentRules.MaximumImageBytes)
            Reject("图片重新编码后超过 4 MiB；请使用较小的图片，不会发送未经处理的原文件。");
        output.Seek(0);
        byte[] encoded = new byte[checked((int)output.Size)];
        try
        {
            using (var stream = output.AsStreamForRead())
                await stream.ReadExactlyAsync(encoded, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return attachment with { ImageBase64 = Convert.ToBase64String(encoded) };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
        }
    }
}
