namespace TheOrder.Platform.Windows;

public sealed class IllusoryBodyPreferencesStore(NativeConfiguration configuration)
    : FlatPreferencesStore<IllusoryBodyPreference>(configuration, "native-illusory-body-v1.json",
        "当前资料无法保存超分插件设置。", new(), null,
        nameof(IllusoryBodyPreference.GpuDevice), nameof(IllusoryBodyPreference.SavePowerOnStillImages))
{
    private protected override PreferenceRead<IllusoryBodyPreference> Interpret(PreferenceProblem? problem,
        IllusoryBodyPreference value) =>
        problem is null && value.IsValid() ? new(value) : new(new(), UiText.Get("超分插件设置无法读取，已保留原文件。"), ReadOnly: true);

    private protected override void ValidateForSave(IllusoryBodyPreference value)
    {
        if (!value.IsValid()) throw new InvalidDataException(UiText.Get("超分插件设置无效。"));
    }
}
