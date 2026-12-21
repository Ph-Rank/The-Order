using System.Text.RegularExpressions;

namespace TheOrder.Application;

// Only classifies names. Selection, path identity and process ownership are checked separately.
public static partial class LaunchFileRules
{
    // The file picker also lists tools that are never chosen automatically.
    public static bool IsLaunchFile(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
        IsCommandScript(name);

    public static bool IsCommandScript(string name) => name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    private static bool IsGameExecutable(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        !ExcludedExecutable().IsMatch(name);

    private static bool IsLauncherScript(string name) => IsCommandScript(name) &&
        !ExcludedExecutable().IsMatch(Path.ChangeExtension(name, ".exe"));

    internal static bool CanImport(string name) => IsGameExecutable(name) || IsLauncherScript(name);

    // BAT scripts need an explicit first choice. Existing CMD selections can still be automatic.
    internal static bool CanAutoSelect(string name) => IsGameExecutable(name) ||
        (name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && IsLauncherScript(name));

    // Generic auxiliary names are negative evidence only; parent/creation/image/window
    // evidence is still required for every accepted continuation.
    public static bool IsContinuationExecutable(string name) => IsGameExecutable(name)
        && !Regex.IsMatch(name,
            @"^(?:helper|launcher|config|settings|updater|crashreporter)(?:[._ -].*)?\.exe$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex(@"^(?:unins\d*|uninstall(?:er)?|setup|" +
        @"install(?:er)?|vcredist.*|vc_redist.*|dxsetup|directx.*|redist.*|unitycrashhandler.*|crashreport.*|" +
        @"updater?|configure|configuration)(?:[._ -].*)?\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExcludedExecutable();
}
