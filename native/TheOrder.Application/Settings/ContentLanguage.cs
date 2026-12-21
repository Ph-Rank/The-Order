namespace TheOrder.Application;

// Display projections only. These identities describe the source of a field;
// neither a language preference nor a translation establishes entity equality.
public sealed record ContentIdentity(string Provider, string Resource, string Id);

public enum ContentTextOrigin
{
    ProviderOriginal,
    ProviderTranslation,
    HumanTranslation,
    MachineTranslation,
    ProviderMachineTranslation
}

public sealed record ContentText(ContentIdentity Identity, string Field, string Text, string Language,
    ContentTextOrigin Origin = ContentTextOrigin.ProviderOriginal, bool IsOriginal = false,
    string? LanguageHint = null, string? Attribution = null)
{
    public bool IsMachine => Origin is ContentTextOrigin.MachineTranslation or
        ContentTextOrigin.ProviderMachineTranslation;
}

public sealed record ContentLanguagePreference(string Preferred = "zh-Hans", string Fallback = "original");

public sealed record ContentSelection(ContentText? Selected, ContentText? Original,
    ImmutableArray<ContentText> Variants)
{
    public string Text => Selected?.Text ?? "";
    public string OriginalText => Original?.Text ?? "";
    public bool HasAlternative => Variants.Any(x => x.Text != Text);

    public string Caption => Selected is null ? "" : ContentLanguage.SourceName(Selected) + " · " +
        (Selected.Language is "" or "und" ? "原文（语言未标注）" : ContentLanguage.LanguageName(Selected.Language)) +
        (Selected.Origin == ContentTextOrigin.ProviderMachineTranslation ? " · 资料源机器译文"
            : Selected.IsMachine ? " · 机器翻译" : Selected.Origin == ContentTextOrigin.HumanTranslation ? " · 人工翻译" : "");
}

public static class ContentLanguage
{
    public const string Original = "original";
    public static readonly string[] Choices = ["zh-Hans", "zh-Hant", "ja", "en", Original];
    private static ContentLanguagePreference? configured;
    private static readonly AsyncLocal<ContentLanguagePreference?> scoped = new();

    // Legacy callers/tests retain their UI-language projection until the app
    // explicitly initializes the independent content companion at startup.
    public static ContentLanguagePreference Current => scoped.Value ?? Volatile.Read(ref configured) ??
        new(UiText.Language);
    public static string Preferred => Current.Preferred;

    public static bool Valid(ContentLanguagePreference? value) => value is not null &&
        Choices.Contains(value.Preferred, StringComparer.Ordinal)
        && Choices.Contains(value.Fallback, StringComparer.Ordinal);

    public static void Configure(ContentLanguagePreference value)
    {
        if (!Valid(value)) throw new ArgumentException("Unsupported content language");
        Volatile.Write(ref configured, value);
    }

    public static IDisposable ForPreference(ContentLanguagePreference value)
    {
        if (!Valid(value)) throw new ArgumentException("Unsupported content language");
        var old = scoped.Value;
        scoped.Value = value;
        return new Scope(() => scoped.Value = old);
    }

    private sealed class Scope(Action exit) : IDisposable { public void Dispose() => exit(); }

    public static string Normalize(string? value)
    {
        var tag = value?.Trim().Replace('_', '-').ToLowerInvariant() ?? "und";
        if (tag is "" or "und") return "und";
        if (tag is "chi" or "zho" or "zh") return "zh"; // Language alone does not declare a script.
        if (tag.StartsWith("zh-hant", StringComparison.Ordinal) || tag.StartsWith("zh-tw", StringComparison.Ordinal)
            || tag.StartsWith("zh-hk", StringComparison.Ordinal) || tag.StartsWith("zh-mo", StringComparison.Ordinal))
            return "zh-Hant";
        if (tag.StartsWith("zh-hans", StringComparison.Ordinal) || tag.StartsWith("zh-cn", StringComparison.Ordinal) ||
            tag.StartsWith("zh-sg", StringComparison.Ordinal))
            return "zh-Hans";
        return tag is "jpn" or "ja" || tag.StartsWith("ja-", StringComparison.Ordinal) ? "ja"
            : tag is "eng" or "en" || tag.StartsWith("en-", StringComparison.Ordinal) ? "en" : tag;
    }

    public static string LanguageName(string value) => Normalize(value) switch
    {
        "zh-Hans" => "简体中文",
        "zh-Hant" => "繁體中文",
        "zh" => "中文（字形未标注）",
        "ja" => "日本語",
        "en" => "English",
        Original => "原文",
        "und" => "语言未标注",
        var tag => tag
    };

    public static string Term(string value) => Preferred == Original ? value : CatalogVocabulary.Name(value, Preferred);

    public static string SourceName(ContentText value) =>
        value.Identity.Provider + (value.Attribution is { Length: > 0 } source && source != "original"
        ? " / " + source
        : "");

    private static bool TextValid(ContentText value) => value.Identity is { } id
        && MediaFields.Line(id.Provider, 300, false) && MediaFields.Line(id.Resource, 300, false)
        && MediaFields.Line(id.Id, 300, false) && MediaFields.Line(value.Field, 300, false)
        && MediaFields.Text(value.Text, 200000, false) && value.Language is { Length: <= 64 } &&
        Enum.IsDefined(value.Origin)
        && (value.Attribution is null || MediaFields.Line(value.Attribution, 200))
        && (value.LanguageHint is null || MediaFields.Line(value.LanguageHint, 64));

    // Both full text variants and the short entity names on a card use the
    // same ordering. Ties keep the provider's order and the actual source row.
    internal static T? Best<T>(IEnumerable<T> rows, ContentLanguagePreference preference,
        Func<T, (string Language, string? Hint, bool Original, bool Machine)> describe) where T : class
    {
        T? choice = null;
        var best = (int.MaxValue, true);
        foreach (var row in rows)
        {
            var (tag, hint, original, machine) = describe(row);
            var language = Normalize(tag);
            var undeclared = language == "und";
            // A hint affects ranking only. It never becomes a declared language.
            var rank = Rank(undeclared ? Normalize(hint) : language, original, machine, preference);
            if (machine && (preference.Preferred == Original || rank >= 6)) continue;
            if ((rank, undeclared).CompareTo(best) >= 0) continue;
            choice = row;
            best = (rank, undeclared);
        }
        return choice;
    }

    private static int Rank(string language, bool original, bool machine, ContentLanguagePreference preference)
    {
        var preferred = preference.Preferred;
        if (preferred == Original) return original ? 0 : 8;
        // Prefer non-machine Chinese in either script before provider machine translations.
        if (language == preferred) return machine ? 2 : 0;
        if (preferred.StartsWith("zh-", StringComparison.Ordinal)
            && (language == "zh" || language.StartsWith("zh-", StringComparison.Ordinal)))
            return machine ? 3 : 1;
        if (preference.Fallback != Original && language == preference.Fallback)
            return machine ? 5 : 4;
        return original ? 6 : 8;
    }

    public static ContentSelection Select(IEnumerable<ContentText> variants,
        ContentLanguagePreference? preference = null)
    {
        var selectedPreference = preference ?? Current;
        if (!Valid(selectedPreference)) throw new ArgumentException("Unsupported content language");
        var all = variants.Where(x => x is not null && TextValid(x)).Distinct().Take(256).ToImmutableArray();
        // Translations already returned by the provider are display variants,
        // including provider-labelled machine translations. Optional local packs
        // remain disabled; source identities and unknown languages are not guessed.
        var selected = Best(all.Where(x => x.Origin != ContentTextOrigin.MachineTranslation), selectedPreference,
            static x => (x.Language, x.LanguageHint, x.IsOriginal, x.IsMachine));
        var original = all.FirstOrDefault(x => x.IsOriginal && !x.IsMachine);
        return new(selected, original, all);
    }

    public static ContentSelection Raw(ContentIdentity identity, string field, string text, string language = "und")
        => Select([new(identity, field, text, language, IsOriginal: true)]);

    public static ContentSelection Catalog(ContentIdentity identity, string field,
        IEnumerable<CatalogLocalizedText>? values, string original, string? originalLanguage = null)
    {
        var sourceRows = (values ?? []).ToArray();
        var hasOriginalLanguage = originalLanguage is { Length: > 0 } &&
            sourceRows.Any(x => !x.IsMachine && Normalize(x.Language) == Normalize(originalLanguage));
        ContentText Variant(CatalogLocalizedText x)
        {
            var isOriginal = !x.IsMachine && (x.Source == "original" || (hasOriginalLanguage
                ? Normalize(x.Language) == Normalize(originalLanguage)
                : x.Value == original));
            return new(identity, field, x.Value, Normalize(x.Language),
                x.IsMachine ? ContentTextOrigin.ProviderMachineTranslation
                : isOriginal
                    ? ContentTextOrigin.ProviderOriginal
                    : ContentTextOrigin.ProviderTranslation, isOriginal, Attribution: x.Source);
        }
        var rows = sourceRows.Select(Variant).ToList();
        if (!rows.Any(x => x.Text == original))
            rows.Add(new(identity, field, original, "und", IsOriginal: !rows.Any(x => x.IsOriginal)));
        return Select(rows);
    }

    public static ContentSelection CatalogSynopsis(WorkMetadata work) =>
        Catalog(new("NextMoe", "Work", work.Id), "synopsis",
        work.Presentation?.Introductions, work.Description,
        work.Presentation?.Names?.FirstOrDefault(x => x.Source == "original")?.Language);

    public static ContentSelection Aliases(ContentIdentity identity, IEnumerable<string> values)
        => Select(values.Select(x => new ContentText(identity, "aliases", x, "und", IsOriginal: true)));

    private static string ProseHint(string text, string providerLocale)
        => text.Any(c => c is >= '\u3040' and <= '\u30ff') ? "ja"
        : text.Any(c => c is >= '\u3400' and <= '\u9fff') && providerLocale == "en" ? "und" : providerLocale;

    public static IEnumerable<ContentText> BangumiTitles(BangumiSubjectDetails value)
    {
        var id = new ContentIdentity("Bangumi", "Subject:" + value.Kind, value.Id);
        yield return new(id, "title", value.OriginalTitle.Length > 0
            ? value.OriginalTitle
            : value.Title, "und", IsOriginal: true);
        // ChineseTitle is the actual name_cn field. Legacy cache fallback is
        // only a locale hint, never a newly asserted translation.
        if (value.ChineseTitle is { Length: > 0 } chinese)
            yield return new(id, "title", chinese, "zh", ContentTextOrigin.ProviderTranslation);
        else if (value.Title != value.OriginalTitle)
            yield return new(id, "title", value.Title, "und", ContentTextOrigin.ProviderTranslation,
                LanguageHint: "zh-Hans");
    }

    public static ContentSelection BangumiTitle(BangumiSubjectDetails value) => Select(BangumiTitles(value));

    public static ContentSelection AniListTitle(AniListMedia media, BangumiSubjectDetails? bridge = null,
        bool trusted = false)
    {
        var id = new ContentIdentity("AniList", media.Kind.ToString(),
            media.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var rows = new List<ContentText> { new(id, "title", media.NativeTitle.Length > 0
            ? media.NativeTitle
            : media.Title, "und", IsOriginal: true,
                LanguageHint: media.NativeTitle.Any(c => c is >= '\u3040' and <= '\u9fff') ? "ja" : null),
            new(id, "title", media.EnglishTitle, "en", ContentTextOrigin.ProviderTranslation),
            new(id, "title", media.RomajiTitle ?? "", "und", ContentTextOrigin.ProviderTranslation,
                LanguageHint: "ja") };
        if (trusted && bridge is not null && (media.Kind == AniListMediaKind.Anime
            ? bridge.Kind == BangumiRelationKind.Anime
            : bridge.Kind == BangumiRelationKind.Book))
            rows.AddRange(BangumiTitles(bridge));
        return Select(rows);
    }

    public static ContentSelection Synopsis(AniListDetails? details, BangumiSubjectDetails? bridge, bool trusted)
    {
        var rows = new List<ContentText>();
        if (details is not null)
            rows.Add(new(new("AniList", details.Media.Kind.ToString(),
                details.Media.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                       "synopsis", details.Description, "und", IsOriginal: true,
                LanguageHint: ProseHint(details.Description, "en")));
        if (bridge is not null && (details is null || trusted && (details.Media.Kind == AniListMediaKind.Anime
            ? bridge.Kind == BangumiRelationKind.Anime
            : bridge.Kind == BangumiRelationKind.Book)))
            rows.Add(new(new("Bangumi", "Subject:" + bridge.Kind, bridge.Id),
                       "synopsis", bridge.Summary, "und", IsOriginal: details is null,
                LanguageHint: ProseHint(bridge.Summary, "zh-Hans")));
        return Select(rows);
    }

    public static ContentSelection Person(AniListPerson person, string resource = "Person")
    {
        var id = new ContentIdentity("AniList", resource,
            person.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Select([new(id, "name", person.NativeName.Length > 0
            ? person.NativeName
            : person.Name, "und", IsOriginal: true, LanguageHint: "ja"),
            new(id, "name", person.Name, "und", ContentTextOrigin.ProviderTranslation, LanguageHint: "en")]);
    }

    public static ContentSelection MusicTitle(MusicBrainzAlbum album, BangumiSubjectDetails? bridge, bool trusted)
    {
        var rows = new List<ContentText> { new(new("MusicBrainz", "Release", album.Release.Id),
            "title", album.Release.Title,
            "und", IsOriginal: true, LanguageHint: Normalize(album.Release.TextLanguage)) };
        if (trusted && bridge?.Kind == BangumiRelationKind.Music)
            rows.AddRange(BangumiTitles(bridge));
        return Select(rows);
    }

    public static ContentSelection PublicationTitle(BookPublication publication)
        => Select([new(new("NDL", publication.Identity.Level.ToString(), publication.Id), "title", publication.Title,
            "und", IsOriginal: true, LanguageHint: publication.Languages.Length == 1
                ? Normalize(publication.Languages[0])
                : null)]);
}

// Translation is limited to a separate synopsis variant. Never translate identity fields.
public sealed record LocalTranslationRequest(ContentIdentity Identity, string Field, string SourceText,
    string SourceLanguage, string TargetLanguage)
{
    public bool IsEligible => Identity is not null && Field == "synopsis" && !string.IsNullOrWhiteSpace(SourceText) &&
        SourceText.Length <= 65536
        && !SourceText.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
        && ContentLanguage.Choices.Contains(TargetLanguage, StringComparer.Ordinal) &&
        TargetLanguage != ContentLanguage.Original;
}
