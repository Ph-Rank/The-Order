namespace TheOrder.Presentation;

// Selection is persisted immediately; apply on the next ordinary launch, so a
// language change cannot destroy a draft, queued import or running game/session.
public sealed class LanguageSettings(IPreferenceStore<LanguagePreference> store, string systemLanguage,
    bool enableSelection = true)
    : PreferenceEditor<LanguagePreference>(store, enabled: enableSelection)
{
    public string Selected { get; private set; } = UiText.System;
    public string Effective { get; private set; } = enableSelection
        ? UiText.Resolve(UiText.System, systemLanguage)
        : "zh-Hans";
    public bool SelectionAvailable { get; } = enableSelection;
    public string SystemLanguage { get; } = systemLanguage;

    protected override void Loaded(PreferenceRead<LanguagePreference> read)
    {
        // A Chinese-only build keeps the saved preference without applying or overwriting it.
        Selected = read.Preference.Language;
        Effective = SelectionAvailable ? UiText.Resolve(Selected, SystemLanguage) : "zh-Hans";
        UiText.Configure(Effective, SystemLanguage);
        Message = UiText.Get(read.Warning ?? "界面和目录资料优先使用所选语言；缺少译文时保留原文。");
    }

    protected override void Unavailable()
    {
        Effective = SelectionAvailable ? UiText.Resolve(UiText.System, SystemLanguage) : "zh-Hans";
        UiText.Configure(Effective, SystemLanguage);
        Message = UiText.Get("语言设置未能读取，已跟随系统；原文件保留。");
    }

    public Task ChangeAsync(string value)
    {
        if (!CanChange || value == Selected) return Task.CompletedTask;
        if (!UiText.ValidChoice(value)) throw new ArgumentException("Unsupported UI language");
        Message = UiText.Get("正在保存…");
        return WriteAsync(new(value));
    }

    protected override async Task SaveAsync(LanguagePreference value)
    {
        try
        {
            await Store.SaveAsync(value);
            Selected = value.Language;
            Message = UiText.Get("已保存。语言将在正常退出并重新打开后生效；当前编辑和计时不受影响。");
        }
        catch (Exception)
        {
            Message = UiText.Get("语言设置未能保存，仍使用原选项；请重试。");
        }
    }
}
