using static TheOrder.Platform.Windows.PreferenceProblem;

namespace TheOrder.Platform.Windows;

public sealed class ContentLanguagePreferencesStore(NativeConfiguration configuration, Func<PersistenceStage,
    Task>? probe = null)
    : FlatPreferencesStore<ContentLanguagePreference>(configuration, ContentLanguagePreferencesStore.FileName,
        "Native profile required", new(), probe)
{
    public const string FileName = "native-content-language-v1.json";

    private protected override PreferenceRead<ContentLanguagePreference> Interpret(PreferenceProblem? problem,
        ContentLanguagePreference value) =>
        problem switch
        {
            TooLarge => new(new(), "资料语言偏好文件过大，原文件保留。", true),
            UnsupportedVersion or UnknownField => new(new(), "资料语言偏好版本不受支持，原文件保留。", true),
            Identity => new(new(), "资料语言偏好不属于当前资料，原文件保留。", true),
            Malformed => new(new(), "资料语言偏好格式损坏，仍使用默认选项；可重新选择。"),
            null => ContentLanguage.Valid(value) ? new(value) : new(new(), "资料语言选项不受支持，原文件保留。", true),
            _ => throw new InvalidOperationException()
        };

    private protected override void ValidateForSave(ContentLanguagePreference value)
    {
        if (!ContentLanguage.Valid(value))
            throw new ArgumentException("Unsupported content language");
    }
}
