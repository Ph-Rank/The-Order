namespace TheOrder.Application;

// A read-only projection. Never feed it into recognition or a library transaction.
public static class CatalogLanguage
{
    public const int DisplaySchema = 3;

    public static string Normalize(string language)
    {
        var tag = language.Replace('_', '-').ToLowerInvariant();
        if (tag.StartsWith("zh"))
            return tag.Contains("hant") || tag.StartsWith("zh-tw") || tag.StartsWith("zh-hk") || tag.StartsWith("zh-mo")
                ? "zh-Hant"
                : "zh-Hans";
        return tag.StartsWith("ja") ? "ja" : tag.StartsWith("en") ? "en" : tag;
    }

    public static CatalogLocalizedText? Select(IEnumerable<CatalogLocalizedText> values)
    {
        var rows = values.Where(v => MediaFields.Text(v.Value, 200000, false) &&
            ContentLanguage.Normalize(v.Language).Length <= 64)
            .OrderBy(v => v.Source is not ("kungal" or "curated")).Take(256);
        return ContentLanguage.Best(rows, ContentLanguage.Current,
            static v => (v.Language, null, v.Source == "original" && !v.IsMachine, v.IsMachine));
    }

    public static string Name(CatalogEntityRef entity)
    {
        var names = entity.Names ?? [];
        var preferred = ContentLanguage.Preferred;
        if (entity.Kind == CatalogEntityKind.Character && IsUnnamed(Original(entity) ?? entity.Name))
            return UiText.Get("未公开姓名");
        if (preferred == ContentLanguage.Original) return Original(entity) ?? entity.Name;
        var exact = Select(names.Where(n => Normalize(n.Language) == preferred));
        if (entity.Kind is CatalogEntityKind.Tag or CatalogEntityKind.Trait)
            return exact?.Value ?? CatalogVocabulary.Name(Original(entity) ?? entity.Name, preferred);
        if (entity.Kind is CatalogEntityKind.Character or CatalogEntityKind.CreditName or CatalogEntityKind.Person)
        {
            var original = Original(entity);
            // Some upstream rows label a Latin transcription "ja". A Japanese
            // UI should retain the published original script instead. English
            // uses a published en/latin name, otherwise the original consistently
            // for both characters and voices (not a Chinese fallback or a guessed reading).
            if (preferred == "ja" && original is not null && HasJapaneseScript(original) &&
                (exact is null || !HasJapaneseScript(exact.Value)))
                return original;
            if (exact is not null) return exact.Value;
            if (preferred is "ja" or "en" && original is not null) return original;
        }
        return exact?.Value ?? Select(names)?.Value ?? entity.Name;
    }

    private static string? Original(CatalogEntityRef entity) =>
        entity.Names?.LastOrDefault(n => n.Source == "original")?.Value
        ?? entity.Names?.LastOrDefault(n => n.Language.Length == 0)?.Value;

    private static bool HasJapaneseScript(string value) =>
        value.Any(c => c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff');

    private static bool IsUnnamed(string value) =>
        value.Trim().Normalize(System.Text.NormalizationForm.FormKC) is { Length: > 0 } name && name.All(c => c == '?');

    public static CatalogEntityRef Project(CatalogEntityRef entity) => entity with
    {
        Name = Name(entity),
        Subtitle = Relation(entity)
    };

    public static string? Relation(CatalogEntityRef entity) => entity.Subtitle is { Length: > 0 } subtitle
        ? UiText.Get(subtitle) : entity.Relation switch
        {
            "adaptation_of" => UiText.Get("改编自"),
            "adapted_as" or "has_adaptation" => UiText.Get("被改编为"),
            "alternative_version" => UiText.Get("不同演绎"),
            "shares_character" => UiText.Get("角色出演"),
            "side_story_of" => UiText.Get("有外传"),
            "parent_story" or "parent_story_of" => UiText.Get("外传作品"),
            "sequel" => UiText.Get("续作"),
            "prequel" => UiText.Get("前作"),
            "remake_of" => UiText.Get("重制自"),
            "remade_as" or "has_remake" => UiText.Get("重制版"),
            "fandisc_of" => UiText.Get("关联本篇"),
            "has_fandisc" => UiText.Get("Fan disc"),
            _ => null
        };

    public static string Title(WorkMetadata work) => work.Presentation?.Names is not { Length: > 0 }
        ? ContentLanguage.Preferred == ContentLanguage.Original && work.OriginalTitle.Length > 0
            ? work.OriginalTitle
            : work.Title
        : ContentLanguage.Catalog(new("NextMoe", "Work", work.Id), "title", work.Presentation.Names,
            work.OriginalTitle.Length > 0 ? work.OriginalTitle : work.Title).Text;

    private static ImmutableArray<CatalogEntityRef> Names(ImmutableArray<CatalogEntityRef> rows) =>
        [.. rows.Select(Project)];

    // Library banners never need the cast, credits, tags or synopsis.
    public static WorkMetadata Facts(WorkMetadata work)
    {
        if (work.Presentation is not { } p) return work;
        var companies = Names(p.Companies);
        string Developer(string name)
        {
            for (int i = 0; i < p.Companies.Length; i++)
                if (p.Companies[i].Name == name) return companies[i].Name;
            return name;
        }
        return work with
        {
            Title = Title(work),
            Developers = [.. work.Developers.Select(Developer)],
            Presentation = p with { Companies = companies, Engines = Names(p.Engines) }
        };
    }

    public static WorkMetadata Project(WorkMetadata work, ContentSelection? synopsis = null)
    {
        if (work.Presentation is null) return work;
        var intro = (synopsis ?? ContentLanguage.CatalogSynopsis(work)).Selected;
        var facts = Facts(work);
        var p = facts.Presentation!;
        var tags = Names(p.Tags);
        return facts with
        {
            Description = intro?.Text ?? (p.Introductions is { Length: > 0 } ? "" : work.Description),
            Tags = tags.IsEmpty ? work.Tags : [.. tags.Select(t => t.Name)],
            Presentation = p with
            {
                IntroSource = intro?.Attribution ?? p.IntroSource,
                Series = Names(p.Series),
                Tags = tags,
                RelatedWorks = Names(CatalogRelatedWorks.Visible(p)),
                Characters = [.. p.Characters.Select(c => c with
                {
                    Entity = Project(c.Entity),
                    Voices = Names(c.Voices)
                })],
                Credits = [.. p.Credits.Select(c => c with { People = Names(c.People) })]
            }
        };
    }

    public static string? Fallback(WorkMetadata work)
    {
        var intro = ContentLanguage.CatalogSynopsis(work).Selected;
        return intro is null || ContentLanguage.Preferred == ContentLanguage.Original ||
            Normalize(intro.Language) == ContentLanguage.Preferred
            ? null
            : "简介 · " + LanguageName(intro.Language);
    }

    public static string LanguageName(string language) => Normalize(language) switch
    {
        "zh-Hans" => "简体中文",
        "zh-Hant" => "繁體中文",
        "ja" => "日本語",
        "en" => "English",
        _ => language
    };
}
