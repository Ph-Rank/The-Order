namespace TheOrder.Platform.Windows;

public sealed class MaterialPreferencesStore(NativeConfiguration configuration, Func<PersistenceStage,
    Task>? probe = null)
    : FlatPreferencesStore<MaterialPreference>(configuration, MaterialPreferencesStore.FileName,
        "Native profile required for material persistence", new(), probe)
{
    public const string FileName = "native-material-v1.json";

    private protected override PreferenceRead<MaterialPreference> Interpret(PreferenceProblem? problem,
        MaterialPreference value) =>
        problem switch
        {
            { } error => UseDefault(error, "材质设置", "已使用标准材质"),
            null when value.Selection() is null =>
                new(new(), UiText.Get("材质选项未知，已使用标准材质；可重新选择。")),
            null => new(value)
        };

    private protected override void ValidateForSave(MaterialPreference value)
    {
        if (value.Selection() is null)
            throw new ArgumentException("Unknown material mode", "preference");
    }
}
