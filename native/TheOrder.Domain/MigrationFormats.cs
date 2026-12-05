namespace TheOrder.Domain;

public static class MigrationFormats
{
    public static string? ForManager(string manager) => manager switch
    {
        "potatovn" => "potatovn-export-json-v1", "vnite" => "vnite-pouchdb-v4",
        "reinamanager" => "reinamanager-sqlite-v32", "playnite" => "playnite10-litedb4",
        "lunabox" => "lunabox-duckdb-csv-v1", _ => null
    };
    public static bool Valid(string manager, string format) => ForManager(manager) is { } expected && format == expected;
    public static string Display(string manager) => manager switch
    { "potatovn" => "PotatoVN", "vnite" => "Vnite", "reinamanager" => "ReinaManager", "playnite" => "Playnite", "lunabox" => "LunaBox", _ => "未知管理器" };
}
