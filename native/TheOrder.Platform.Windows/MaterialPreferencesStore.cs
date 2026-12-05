using TheOrder.Application;
using static TheOrder.Platform.Windows.PreferenceProblem;

namespace TheOrder.Platform.Windows;

public sealed class MaterialPreferencesStore(NativeConfiguration configuration, Func<PersistenceStage, Task>? probe = null)
    : FlatPreferencesStore<MaterialPreference>(configuration, MaterialPreferencesStore.FileName, "Native profile required for material persistence", new(), probe)
{
    public const string FileName = "native-material-v1.json";
    private protected override PreferenceRead<MaterialPreference> Interpret(PreferenceProblem? problem, MaterialPreference value) =>
        problem switch
        {
            TooLarge => new(new(), UiText.Get("材质设置文件过大，已使用标准材质；原文件保留。"), true),
            UnsupportedVersion => new(new(), UiText.Get("材质设置版本不受支持，已使用标准材质；原文件保留。"), true),
            UnknownField => new(new(), UiText.Get("材质设置包含不受支持的字段，已使用标准材质；原文件保留。"), true),
            Identity => new(new(), UiText.Get("材质设置不属于当前资料，已使用标准材质；原文件保留。"), true),
            Malformed => new(new(), UiText.Get("材质设置格式损坏，已使用标准材质；可重新选择。")),
            null when !MaterialActivationPolicy.Known(value.Mode) =>
                new(new(), UiText.Get("材质选项未知，已使用标准材质；可重新选择。")),
            null => new(value),
            _ => throw new InvalidOperationException()
        };

    private protected override void ValidateForSave(MaterialPreference value)
    {
        if (!MaterialActivationPolicy.Known(value.Mode)) throw new ArgumentException("Unknown material mode", "preference");
    }
}
