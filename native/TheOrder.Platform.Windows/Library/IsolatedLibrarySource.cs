using System.Text;

namespace TheOrder.Platform.Windows;

public static class IsolatedLibrarySource
{
    public const string MarkerName = ".the-order-synthetic";
    public const string MarkerValue = "the-order-native-phase1-synthetic-v1";

    public static FileStream OpenRead(string? explicitDirectory)
        => WindowsFilesystemIdentity.OpenChecked(Path.Combine(ValidateDirectory(explicitDirectory), ProfileComponents.Library));

    internal static string ValidateDirectory(string? explicitDirectory)
    {
        string root;
        try
        {
            root = ProfilePathGuard.Validate(explicitDirectory);
        }
        catch (NativeProfileException)
        {
            throw new DataIsolationException(UiText.Get("资料路径命名空间或范围不符合隔离要求，已在访问前拒绝。"));
        }
        ProfilePathGuard.BeforeFilesystem();
        for (DirectoryInfo? current = new(root); current is not null; current = current.Parent)
        {
            if (!current.Exists) throw new DirectoryNotFoundException();
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new DataIsolationException(UiText.Get("合成资料目录不能经过链接或重解析点。"));
        }
        var markerPath = Path.Combine(root, MarkerName);
        if (!File.Exists(markerPath))
            throw new DataIsolationException(UiText.Get("缺少合成资料标记，已拒绝读取。"));
        using (var marker = WindowsFilesystemIdentity.OpenChecked(markerPath))
        {
            if (marker.Length > 128) throw new DataIsolationException(UiText.Get("合成资料标记无效。"));
            using var text = new StreamReader(marker, Encoding.UTF8, true, 128);
            if (text.ReadToEnd().Trim() != MarkerValue)
                throw new DataIsolationException(UiText.Get("缺少有效合成资料标记，已拒绝读取。"));
        }
        return root;
    }
}
