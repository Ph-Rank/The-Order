namespace TheOrder.Platform.Windows;

public sealed class LanguagePreferencesStore(NativeConfiguration configuration, Func<PersistenceStage,
    Task>? probe = null)
    : FlatPreferencesStore<LanguagePreference>(configuration, LanguagePreferencesStore.FileName,
        "Native profile required for language preferences", new(), probe)
{
    public const string FileName = "native-language-v1.json";

    private protected override PreferenceRead<LanguagePreference> Interpret(PreferenceProblem? problem,
        LanguagePreference value) =>
        problem switch
        {
            { } error => UseDefault(error, "语言设置", "已跟随系统", localize: false),
            null when !UiText.ValidChoice(value.Language) => new(new(), "语言设置包含不受支持的语言，已跟随系统；原文件保留。", true),
            null => new(value)
        };

    private protected override void ValidateForSave(LanguagePreference value)
    {
        if (!UiText.ValidChoice(value.Language))
            throw new ArgumentException("Unsupported UI language");
    }
}
