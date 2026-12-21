namespace TheOrder.Presentation;

public sealed class GlobalLaunchSettings(
    IPreferenceStore<GlobalLaunchDefaults> store,
    LaunchPolicy policy,
    IFilesystemIdentity filesystem) : PreferenceEditor<GlobalLaunchDefaults>(store)
{
    private GlobalLaunchDefaults draft = new();

    public LaunchPolicy Policy { get; } = policy;
    public GlobalLaunchDefaults Saved => Policy.Current;
    public bool HasChanges => draft != Saved;
    public bool CanSave => CanChange && HasChanges;

    public bool LocaleEmulatorEnabled
    {
        get => draft.LocaleEmulatorEnabled;
        set => Edit(draft with { LocaleEmulatorEnabled = value });
    }

    public string LocaleEmulatorPath
    {
        get => draft.LocaleEmulatorPath ?? "";
        set => Edit(draft with { LocaleEmulatorPath = NormalizePath(value) });
    }

    public bool MagpieEnabled
    {
        get => draft.MagpieEnabled;
        set => Edit(draft with { MagpieEnabled = value });
    }

    public string MagpiePath
    {
        get => draft.MagpiePath ?? "";
        set => Edit(draft with { MagpiePath = NormalizePath(value) });
    }

    public bool BackgroundMuteEnabled
    {
        get => draft.BackgroundMuteEnabled;
        set => Edit(draft with { BackgroundMuteEnabled = value });
    }

    private void Edit(GlobalLaunchDefaults value)
    {
        draft = value;
        NotifyAll();
    }

    private static string? NormalizePath(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    protected override void Loaded(PreferenceRead<GlobalLaunchDefaults> read)
    {
        Policy.Apply(read.Preference, !read.ReadOnly);
        draft = read.Preference;
        Message = read.Warning ?? "";
    }

    protected override void Unavailable()
    {
        Policy.Apply(new(), false);
        Message = "全局启动设置暂不可读取，原资料保留。继承设置的游戏暂停启动，请重试打开程序。";
    }

    public Task SaveAsync() => CanSave ? WriteAsync(draft) : Task.CompletedTask;

    protected override async Task SaveAsync(GlobalLaunchDefaults value)
    {
        try
        {
            LaunchPolicy.Validate(value);
            await Task.Run(() => ValidateTools(value));
            await Store.SaveAsync(value);
            // Applying may wait for a synchronous OS creation already in progress;
            // leave the UI thread available throughout that short admission.
            await Task.Run(() => Policy.Apply(value));
            Message = "启动设置已保存。";
        }
        catch (InvalidDataException e)
        {
            Message = e.Message;
        }
        catch
        {
            Message = "启动设置未能保存，仍使用原设置。请重试。";
        }
    }

    private void ValidateTools(GlobalLaunchDefaults value)
    {
        foreach (var (enabled, path, name) in value.Tools())
        {
            if (!enabled) continue;
            if (path is not null && filesystem.Inspect(path, false) is
                { IsValid: true, Observation: { IsDirectory: false, ViaReparsePoint: false } })
                continue;

            throw new InvalidDataException($"请先选择可读取的 {name}，或关闭此工具。未保存本次修改。");
        }
    }

    public void Cancel()
    {
        if (!CanChange) return;
        draft = Saved;
        Message = "已放弃未保存的修改。";
        NotifyAll();
    }
}
