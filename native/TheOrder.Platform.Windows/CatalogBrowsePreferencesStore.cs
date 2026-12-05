using TheOrder.Application;
using static TheOrder.Platform.Windows.PreferenceProblem;

namespace TheOrder.Platform.Windows;

public sealed class CatalogBrowsePreferencesStore(NativeConfiguration configuration, Func<PersistenceStage, Task>? probe = null)
    : FlatPreferencesStore<CatalogBrowsePreference>(configuration, CatalogBrowsePreferencesStore.FileName, "Native profile required for catalog browse preferences", new(), probe)
{
    public const string FileName = "native-catalog-browse-v1.json";
    private protected override PreferenceRead<CatalogBrowsePreference> Interpret(PreferenceProblem? problem, CatalogBrowsePreference value) =>
        problem switch
        {
            TooLarge => new(new(), UiText.Get("内容展示设置文件过大，已隐藏 NSFW；原文件保留。"), true),
            UnsupportedVersion => new(new(), UiText.Get("内容展示设置版本不受支持，已隐藏 NSFW；原文件保留。"), true),
            UnknownField => new(new(), UiText.Get("内容展示设置包含不受支持的字段，已隐藏 NSFW；原文件保留。"), true),
            Identity => new(new(), UiText.Get("内容展示设置不属于当前资料，已隐藏 NSFW；原文件保留。"), true),
            Malformed => new(new(), UiText.Get("内容展示设置格式损坏，已隐藏 NSFW；可重新选择。")),
            null => new(value),
            _ => throw new InvalidOperationException()
        };
}
