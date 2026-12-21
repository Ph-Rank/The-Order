namespace TheOrder.Platform.Windows;

public sealed class CatalogBrowsePreferencesStore(NativeConfiguration configuration, Func<PersistenceStage,
    Task>? probe = null)
    : FlatPreferencesStore<CatalogBrowsePreference>(configuration, CatalogBrowsePreferencesStore.FileName,
        "Native profile required for catalog browse preferences", new(), probe)
{
    public const string FileName = "native-catalog-browse-v1.json";

    private protected override PreferenceRead<CatalogBrowsePreference> Interpret(PreferenceProblem? problem,
        CatalogBrowsePreference value) =>
        problem is { } error ? UseDefault(error, "内容展示设置", "已隐藏 NSFW") : new(value);
}
