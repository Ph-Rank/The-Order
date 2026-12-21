namespace TheOrder.Platform.Windows;

public sealed class RecognitionPreferencesStore(NativeConfiguration configuration, Func<PersistenceStage,
    Task>? probe = null)
    : FlatPreferencesStore<RecognitionPreference>(configuration, RecognitionPreferencesStore.FileName,
        "Native profile required for recognition preferences", new(), probe)
{
    public const string FileName = "native-recognition-ui-v1.json";

    private protected override PreferenceRead<RecognitionPreference> Interpret(PreferenceProblem? problem,
        RecognitionPreference value) =>
        problem is { } error ? UseDefault(error, "识别设置", "已使用默认选项") : new(value);
}
