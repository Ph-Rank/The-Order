using TheOrder.Application;
using static TheOrder.Platform.Windows.PreferenceProblem;

namespace TheOrder.Platform.Windows;

public sealed class RecognitionPreferencesStore(NativeConfiguration configuration, Func<PersistenceStage, Task>? probe = null)
    : FlatPreferencesStore<RecognitionPreference>(configuration, RecognitionPreferencesStore.FileName, "Native profile required for recognition preferences", new(), probe)
{
    public const string FileName = "native-recognition-ui-v1.json";
    private protected override PreferenceRead<RecognitionPreference> Interpret(PreferenceProblem? problem, RecognitionPreference value) =>
        problem switch
        {
            TooLarge => new(new(), UiText.Get("识别设置文件过大，已使用默认选项；原文件保留。"), true),
            UnsupportedVersion => new(new(), UiText.Get("识别设置版本不受支持，已使用默认选项；原文件保留。"), true),
            UnknownField => new(new(), UiText.Get("识别设置包含不受支持的字段，已使用默认选项；原文件保留。"), true),
            Identity => new(new(), UiText.Get("识别设置不属于当前资料，已使用默认选项；原文件保留。"), true),
            Malformed => new(new(), UiText.Get("识别设置格式损坏，已使用默认选项；可重新选择。")),
            null => new(value),
            _ => throw new InvalidOperationException()
        };
}
