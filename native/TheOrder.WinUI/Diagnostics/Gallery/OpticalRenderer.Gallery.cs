using System.Runtime.InteropServices;

namespace TheOrder.WinUI.Materials;

// Only the bounded Test gallery accepts text or image paths. The artwork stage
// supplies decoded pixels to the same begin/end transaction.
internal sealed partial class OpticalRenderer
{
    [DllImport("TheOrder.OpticalMaterial.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int OpticalSceneText(IntPtr handle, string text, float x, float y, float size,
        uint color, uint weight);

    [DllImport("TheOrder.OpticalMaterial.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int OpticalSceneImage(IntPtr handle, string path, float x, float y, float w,
        float h, int fill);

    [DllImport("TheOrder.OpticalMaterial.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int OpticalSceneImageBlur(IntPtr handle, string path, float x, float y,
        float w, float h, int fill, float sigma);

    internal void RenderScene(GalleryScene scene, double scale)
    {
        if (scene.Primitives.Count > 300) throw new ArgumentOutOfRangeException(nameof(scale));
        DrawScene(GalleryScene.Width, GalleryScene.Height, scale, scene.Background, () =>
        {
            foreach (var item in scene.Primitives)
            {
                var hr = item.Kind switch
                {
                    0 => OpticalSceneRect(handle, item.X, item.Y, item.Width, item.Height, item.Color),
                    1 => OpticalSceneText(handle, item.Content!, item.X, item.Y, item.Width, item.Color,
                        checked((uint)item.Option)),
                    2 => OpticalSceneImage(handle, item.Content!, item.X, item.Y, item.Width, item.Height, item.Option),
                    3 => OpticalSceneImageBlur(handle, item.Content!, item.X, item.Y, item.Width,
                        item.Height, item.Option, item.Color),
                    _ => throw new InvalidDataException("Unknown Gallery primitive")
                };
                Marshal.ThrowExceptionForHR(hr);
            }
        });
    }
}
