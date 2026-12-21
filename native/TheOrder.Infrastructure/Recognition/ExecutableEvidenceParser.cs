using System.Security.Cryptography;
using System.Text;
using TheOrder.Infrastructure.Legacy;

namespace TheOrder.Infrastructure.Recognition;

public sealed partial class LocalEvidenceParser
{
    private const string Helper =
        @"^(?:unins\d*|uninst|uninstall(?:er)?|delfile|setup|install(?:er)?|vcredist.*|vc_redist.*|dxsetup|" +
        @"directx.*|redist.*|unitycrashhandler.*|crashreport.*|crashpad.*|updater?|configure|configuration|" +
        @"config|cmvsconfig(?:32|64)?|opensavefolder|openconfigfolder|sigchk|krpatcher|sigluscounter|" +
        @"bootmenu|(?:r18)?dlc|steamclient.*|steam_api.*)(?:[._ -].*)?\.exe$|(?:^|" +
        @"[._ -])(?:r18dlc(?:installer)?|dlcinstaller|patchinstaller|uninstaller|setup|" +
        @"installer)(?:[._ -].*)?\.exe$|check(?:32|64)?\.exe$";
    private const string OtherHelper =
        @"^(?:alpharomdie|smartsteamloader|steamloader|reipatcher)(?:[._ -].*)?\.exe$|^(?:patch(?:er)?|" +
        @"crack(?:er)?|unlocker|keygen)(?:[._ -](?:v?\d+(?:[._-]\d+)*|x64|x86|chs|cht|cn|en|jp))*\.exe$|" +
        @"[._ -](?:crack|patcher|unlocker|keygen)(?:[._ -](?:v?\d+(?:[._-]\d+)*|x64|x86|chs|cht|cn|en|" +
        @"jp))*\.exe$";
    private const string GenericExecutable =
        @"^(?:game(?:exe|application|app)?|application|app|launcher|launch|start|main|engine|bootstrap|" +
        @"cmvs(?:config)?|bhvc|cs2|qlie|imosurume|sigchk|krpatcher|unknown|productname|filedescription|" +
        @"mygame|samplegame|testgame|data\d*|script\d*|resource\d*|system\d*|patch\d*|scenario\d*|movie\d*|" +
        @"sound\d*|voice\d*|image\d*|bgm\d*|unity(?:player|game)?|unreal(?:engine)?|kirikiri(?:z|2)?|" +
        @"krkr(?:z|2)?|tvp|吉里吉里(?:z|2)?|bgi|buriko(?:generalinterpreter)?|siglus(?:engine|start)?|" +
        @"reallive(?:engine|launcher)?|advhd|adv(?:player|engine)?|artemis(?:engine)?|ethornell|" +
        @"renpy(?:game)?|nscripter|onscripter|rpgmaker(?:mv|mz|vx|vxa|xp)?|wolfrpgeditor|" +
        @"tyranobuilder)(?:\d+)?$";
    private const string Engine =
        @"^(?:tvpkirikiri|tvpwin(?:32|64)|kirikiri(?:z|2)?core|吉里吉里(?:z|2)?(?:core|コア)|siglus(?:engine|" +
        @"visualarts|スタートアプリケーション|ゲーム実行エンジン)|(?:ethornell)?burikogeneralinterpreter|unityplayer|renpyruntime)";
    private const string Utility =
        @"^(?:digitalsignature(?:fileintegrity)?checktool|fileintegritychecktool|ファイル(?:破損|整合性)チェック(?:ツール)?|" +
        @"エンジン設定|起動設定|環境設定|alpharomdie)|(?:siglus|alpharom).*(?:一键解锁|解锁工具|破解器)";
    private const string Menu =
        @"(?:\s|[_\-–—])+[（(]?(?:開始メニュー|起動メニュー|スタートメニュー|(?:中文)?模组启动器|start\s*menu|launcher)[）)]?$";

    private static bool Match(string value, string pattern, bool ignoreCase = false) =>
        TitleMatching.Rx(pattern, ignoreCase).IsMatch(value);

    private static bool IsHelper(string name) => Match(name, Helper, true) || Match(name, OtherHelper, true);

    public bool IsUsefulExecutable(string name) => Match(name, @"\.exe$", true) && !IsHelper(name);

    public bool IsUsefulTitle(string title)
    {
        string value = TitleMatching.EvidenceKey(title),
            variant = TitleMatching.Rx(@"(?:(?:chs|cht|cn|jp|patch|crack|x64|x86|32bit|64bit))+$")
                .Replace(TitleMatching.Rx(@"(?:v\d+)$").Replace(value, ""), "");
        return value.Length >= 3 && value.Any(char.IsLetter) && !Match(value, GenericExecutable) &&
            !Match(variant, GenericExecutable) && !Match(value, Engine) && !Match(value, Utility) &&
            !Match(value, @"^(?:microsoft|visualstudio|windowsapplication|todo)");
    }

    private static string CleanResource(string value)
    {
        var text = Clean(value.Split('\0')[0]);
        return text.Length > 512 ? text[..512] : text;
    }

    private static string Stem(string value) => TitleMatching.Rx(@"\.(?:exe|ain|pfs|ypf)$", true)
        .Replace(Path.GetFileName(value.Replace('/', '\\')), "");

    public ExecutableEvidence ReadExecutable(Stream stream, string basename, CancellationToken cancellation)
    {
        var reader = new VersionResources(stream, cancellation);
        if (reader.ReadVersions() is not { } versions) return new(new([], [], [], []), "");

        var hash = CompatibilityHash(basename, versions.Raw, versions.Legacy);
        var parsed = versions.Canonical;

        if (Rejected(parsed))
            return new(new([], [], [], []), hash, true) { EvidenceDigest = Digest(parsed, [], [], true) };

        var titles = new List<LocalTitleEvidence>();
        var companies = new List<string>();

        void Title(string value, string source)
        {
            value = CleanResource(value);
            bool program = source is "product-name" or "file-description";
            if (program) value = TitleMatching.Rx(Menu, true).Replace(value, "").Trim();
            if (IsUsefulTitle(value)) titles.Add(new(value, source));
        }

        foreach (var fields in parsed)
        {
            cancellation.ThrowIfCancellationRequested();
            // Company evidence is valid only alongside an accepted program title in this resource.
            var before = titles.Count;
            foreach (var value in fields.Products) Title(value, "product-name");
            foreach (var value in fields.Descriptions) Title(value, "file-description");
            var hasTitle = titles.Count > before;
            foreach (var value in fields.OriginalNames)
                if (Path.GetExtension(value) is "" ||
                    Path.GetExtension(value).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    Title(Stem(value), "executable-name");
            if (hasTitle)
                companies.AddRange(fields.Companies.Where(c => c.Length > 0 &&
                    !Match(TitleMatching.EvidenceKey(c), @"^(?:companyname|unknown|yourcompany|todo)", true)));
        }

        // ProductName wins a duplicate program title deterministically, not whichever resource
        // happened to arrive first. Keep the existing 16-title / 8-company per-executable limits.
        var acceptedTitles = titles.OrderBy(t => t.Source switch
        {
            "product-name" => 0,
            "file-description" => 1,
            _ => 2
        })
            .ThenBy(t => TitleMatching.EvidenceKey(t.Value), StringComparer.Ordinal)
            .ThenBy(t => t.Value, StringComparer.Ordinal)
            .DistinctBy(t => (t.Source is "product-name" or "file-description"
                ? "program"
                : t.Source, TitleMatching.EvidenceKey(t.Value)))
            .Take(16).ToImmutableArray();
        var acceptedCompanies = companies.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Take(8).ToImmutableArray();
        return new(new(acceptedTitles, [], acceptedCompanies, []), hash)
        {
            EvidenceDigest = Digest(parsed, acceptedTitles, acceptedCompanies, false)
        };
    }

    private static bool Rejected(Fields[] values) =>
        values.Any(f => f.OriginalNames.Any(n => IsHelper(Path.GetFileName(n))));

    private string CompatibilityHash(string basename, List<byte[]> resources, Fields[] legacy)
    {
        if (Rejected(legacy) || !legacy.Any(f => f.Products.Any(p => IsUsefulTitle(p) && !Match(p, Menu, true))))
            return "";

        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var resource in resources) digest.AppendData(resource);
        var name = LegacyPathCase.Lower(basename.Normalize(NormalizationForm.FormKC));
        digest.AppendData(Encoding.UTF8.GetBytes("\0" + name));
        return "pe-version-sha256:" + Convert.ToHexStringLower(digest.GetHashAndReset());
    }

    // Only the four consumed version fields, their presence (missing [] != present [""]),
    // and the bounded effective output participate. Resource order and unrelated metadata do not.
    private static string Digest(Fields[] fields, ImmutableArray<LocalTitleEvidence> titles,
        ImmutableArray<string> companies, bool rejected)
    {
        static string[] Ordered(IEnumerable<string> values) =>
            values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var resources = Ordered(fields.Select(f => JsonSerializer.Serialize(new[]
        {
            Ordered(f.Products),
            Ordered(f.Descriptions),
            Ordered(f.Companies),
            Ordered(f.OriginalNames)
        })));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 2,
            Resources = resources,
            Titles = titles,
            Companies = companies,
            Rejected = rejected
        });
        return "pe-evidence-v2:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
