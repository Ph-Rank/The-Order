using System.Collections.ObjectModel;
using TheOrder.Domain;

namespace TheOrder.Presentation;

public sealed class ArgumentDraft(string value) : ObservableState
{
    public string Text { get; set => Set(ref field, value); } = value;
}

public sealed class InstallationDraft : ObservableState
{
    private readonly InstallationInput original;
    private static readonly LaunchAuxiliaries Inherit = new();
    private LaunchAuxiliaries tools;

    public InstallationDraft(InstallationRow? row = null)
    {
        var installation = row?.Installation;
        Id = installation?.Id ?? Guid.NewGuid().ToString();
        Folder = installation?.Folder ?? "";
        Executable = installation?.Executable ?? "";
        WorkingDirectory = installation?.WorkingDirectory ?? "";
        SaveFolder = installation?.SaveFolder ?? "";
        SteamAppId = installation?.SteamAppId;
        Preferred = row?.Preferred ?? false;
        foreach (var arg in installation?.Arguments ?? []) Arguments.Add(new(arg));

        var saved = installation?.Compatibility;
        LocaleEmulator = saved?.LocaleEmulator ?? "";
        ScalingTool = saved?.ScalingTool ?? "";
        Administrator = saved?.Administrator ?? false;
        HighDpi = saved?.HighDpi ?? false;
        UseSteam = saved?.UseSteam ?? false;

        // New folders inherit. Missing options on an existing row mean legacy,
        // explicit on/off choices that must survive opening and saving the editor.
        tools = installation is null ? Inherit : saved?.Auxiliaries ?? LaunchPolicy.LegacyOverrides(saved);
        original = Input;
    }

    public string Id { get; }
    public string? SteamAppId { get; }
    public string Folder { get; set => Set(ref field, value); }
    public string Executable { get; set => Set(ref field, value); }
    public string WorkingDirectory { get; set => Set(ref field, value); }
    public string SaveFolder { get; set => Set(ref field, value); }
    public bool Preferred { get; set => Set(ref field, value); }
    public bool Administrator { get; set; }
    public bool HighDpi { get; set; }
    public bool UseSteam { get; set; }
    public ObservableCollection<ArgumentDraft> Arguments { get; } = [];

    // Only OptionIndex in XAML needs integer values.
    public int LocaleMode
    {
        get => (int)tools.LocaleEmulator;
        set => SetTools(tools with { LocaleEmulator = (LaunchOverride)value });
    }

    public int MagpieMode
    {
        get => (int)tools.Magpie;
        set => SetTools(tools with { Magpie = (LaunchOverride)value });
    }

    public int MuteMode
    {
        get => (int)tools.BackgroundMute;
        set => SetTools(tools with { BackgroundMute = (LaunchOverride)value });
    }

    public bool MuteInBackground => tools.BackgroundMute == LaunchOverride.Enabled;
    public bool UsesGlobal => tools == Inherit;
    public string HelpersSummary => UsesGlobal ? "使用全局启动设置" : "已为此游戏文件夹自定义辅助工具";
    public string LocaleEmulator { get; private set; }
    public string ScalingTool { get; private set; }

    public string LegacyToolsNotice => string.Join("\n", new[]
    {
        LocaleEmulator.Length == 0 ? null : "保留旧版 Locale Emulator 路径：" + LocaleEmulator,
        ScalingTool.Length == 0 ? null : "保留旧版 Magpie 路径：" + ScalingTool
    }.Where(x => x is not null));

    public void ResetAuxiliaries()
    {
        LocaleEmulator = ScalingTool = "";
        SetTools(Inherit);
        Changed(nameof(LegacyToolsNotice));
    }

    private static readonly System.ComponentModel.PropertyChangedEventArgs[] AuxiliaryProperties = NotificationGroup(
        nameof(LocaleMode), nameof(MagpieMode), nameof(MuteMode), nameof(UsesGlobal), nameof(HelpersSummary));

    private void SetTools(LaunchAuxiliaries value)
    {
        if (value == tools) return;
        tools = value;
        NotifyGroup(AuxiliaryProperties);
    }

    public void SelectFolder(string path)
    {
        if (Path.IsPathFullyQualified(Folder))
        {
            Executable = Rebase(Executable);
            WorkingDirectory = Rebase(WorkingDirectory);
            SaveFolder = Rebase(SaveFolder);
            LocaleEmulator = Rebase(LocaleEmulator);
            ScalingTool = Rebase(ScalingTool);
            Changed(nameof(LegacyToolsNotice));
        }
        Folder = path;

        string Rebase(string value)
        {
            if (!Path.IsPathFullyQualified(value)) return value;
            var relative = Path.GetRelativePath(Folder, value);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith("..\\", StringComparison.Ordinal))
                return value;
            return Path.GetFullPath(relative, path);
        }
    }

    public bool HasChanges => Preferred != original.Preferred || !Input.Value.SameFacts(original.Value);

    public InstallationInput Input => new(new Installation(
        Id, Folder, NullIfEmpty(Executable), [.. Arguments.Select(arg => arg.Text)], NullIfEmpty(WorkingDirectory))
    {
        SaveFolder = NullIfBlank(SaveFolder),
        SteamAppId = SteamAppId,
        Compatibility = new LaunchCompatibility(Administrator, HighDpi,
            LocaleEmulator: tools.LocaleEmulator == LaunchOverride.Enabled ? NullIfBlank(LocaleEmulator) : null,
            ScalingTool: tools.Magpie == LaunchOverride.Enabled ? NullIfBlank(ScalingTool) : null,
            UseSteam: UseSteam, MuteInBackground: MuteInBackground)
        {
            Auxiliaries = tools
        }
    }, Preferred);

    // Keep whitespace-only paths for validation, even though optional extras allow blanks.
    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
