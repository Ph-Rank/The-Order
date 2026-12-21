using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using System.Text.Json;

namespace TheOrder.WinUI;

// A test can write only into its own control directory while its window is alive.
internal sealed class FixtureFiles(string directory, Func<bool> active)
{
    internal string Directory => directory;
    internal bool Active => active();

    private string FixturePath(string name)
    {
        if (!active() || Path.GetFileName(name) != name)
            throw new InvalidOperationException("Bounded Test output required.");
        return Path.Combine(directory, name);
    }

    internal Task WriteAsync(string name, object value) =>
        File.WriteAllBytesAsync(FixturePath(name), JsonSerializer.SerializeToUtf8Bytes(value));

    internal Task AppendAsync(string name, object value) =>
        File.AppendAllTextAsync(FixturePath(name), JsonSerializer.Serialize(value) + "\n");

    internal static bool ValidLabel(string label, int limit = 60) =>
        label.Length > 0 && label.Length <= limit && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    internal async Task CaptureAsync(UIElement view, string label)
    {
        if (!ValidLabel(label, 80)) throw new InvalidDataException();
        var path = FixturePath(label + ".png");
        if (File.Exists(path)) throw new InvalidOperationException("Evidence overwrite forbidden");
        var target = new RenderTargetBitmap();
        await target.RenderAsync(view);
        var pixels = (await target.GetPixelsAsync()).ToArray();
        // Two concurrent captures must never truncate each other's evidence.
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        using var stream = output.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)target.PixelWidth,
            (uint)target.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
    }

}
