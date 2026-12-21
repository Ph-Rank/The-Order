namespace TheOrder.Presentation;

public sealed class ContentLanguageSettings(IPreferenceStore<ContentLanguagePreference> store,
    Action<ContentLanguagePreference>? apply = null)
    : PreferenceEditor<ContentLanguagePreference>(store)
{
    public ContentLanguagePreference Preference { get; private set; } = new();

    protected override void Loaded(PreferenceRead<ContentLanguagePreference> read)
    {
        if (!ContentLanguage.Valid(read.Preference)) throw new InvalidDataException();
        Preference = read.Preference;
        Message = read.Warning ?? "";
        Apply(Preference);
    }

    protected override void Unavailable()
    {
        Message = "资料语言偏好暂不可读取，仍可浏览原始资料。";
        Apply(Preference);
    }

    public Task ChangeAsync(ContentLanguagePreference value)
    {
        if (!ContentLanguage.Valid(value))
            throw new ArgumentException("Unsupported content language");
        if (!CanChange || value == Preference) return Task.CompletedTask;
        return WriteAsync(value);
    }

    protected override async Task SaveAsync(ContentLanguagePreference value)
    {
        try
        {
            await Store.SaveAsync(value);
            Preference = value;
            Apply(value);
            Message = "重新进入详情页后生效。";
        }
        catch (Exception)
        {
            Message = "资料语言偏好未能保存，仍保留原选项；请重试。";
        }
    }

    private void Apply(ContentLanguagePreference value)
    {
        if (apply is null) ContentLanguage.Configure(value);
        else apply(value);
    }
}
