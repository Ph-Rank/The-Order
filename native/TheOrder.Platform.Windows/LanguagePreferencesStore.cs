using TheOrder.Application;
using static TheOrder.Platform.Windows.PreferenceProblem;

namespace TheOrder.Platform.Windows;

public sealed class LanguagePreferencesStore(NativeConfiguration configuration, Func<PersistenceStage, Task>? probe = null)
    : FlatPreferencesStore<LanguagePreference>(configuration, LanguagePreferencesStore.FileName, "Native profile required for language preferences", new(), probe)
{
    public const string FileName = "native-language-v1.json";
    private protected override PreferenceRead<LanguagePreference> Interpret(PreferenceProblem? problem, LanguagePreference value) =>
        problem switch
        {
            TooLarge => new(new(), "语言设置文件过大，已跟随系统；原文件保留。", true),
            UnsupportedVersion => new(new(), "语言设置版本不受支持，已跟随系统；原文件保留。", true),
            UnknownField => new(new(), "语言设置包含不受支持的字段，已跟随系统；原文件保留。", true),
            Identity => new(new(), "语言设置不属于当前资料，已跟随系统；原文件保留。", true),
            Malformed => new(new(), "语言设置格式损坏，已跟随系统；可重新选择。"),
            null when !UiText.ValidChoice(value.Language) => new(new(), "语言设置包含不受支持的语言，已跟随系统；原文件保留。", true),
            null => new(value),
            _ => throw new InvalidOperationException()
        };

    private protected override void ValidateForSave(LanguagePreference value)
    {
        if (!UiText.ValidChoice(value.Language)) throw new ArgumentException("Unsupported UI language");
    }
}
