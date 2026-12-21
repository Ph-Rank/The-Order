using System.Collections.Immutable;

namespace TheOrder.Domain;

public static class MigrationFormats
{
    public static ImmutableArray<(string Manager, string Name, string Format)> Supported { get; } =
    [
        ("potatovn", "PotatoVN", "potatovn-export-json-v1"),
        ("vnite", "Vnite", "vnite-pouchdb-v4"),
        ("reinamanager", "ReinaManager", "reinamanager-sqlite-v32"),
        ("playnite", "Playnite", "playnite10-litedb4"),
        ("lunabox", "LunaBox", "lunabox-duckdb-csv-v1")
    ];

    public static bool Valid(string manager, string format)
    {
        foreach (var item in Supported)
            if (item.Manager == manager) return item.Format == format;
        return false;
    }

    public static string Format(string manager) => Supported.First(f => f.Manager == manager).Format;

    public static string Display(string manager) => Supported.FirstOrDefault(f => f.Manager == manager).Name ?? "未知管理器";
}
