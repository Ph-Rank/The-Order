namespace TheOrder.Presentation;

public sealed class CatalogBrowseSettings(IPreferenceStore<CatalogBrowsePreference> store, CatalogBrowsePolicy policy)
    : PreferenceEditor<CatalogBrowsePreference>(store, UiText.Get("正在读取内容设置…"))
{
    public CatalogBrowsePolicy Policy { get; } = policy;
    public bool ShowNsfw => Policy.Capture().ShowNsfw;

    protected override void Loaded(PreferenceRead<CatalogBrowsePreference> read)
    {
        Policy.Set(read.Preference.ShowNsfw);
        Message = read.Warning ?? UiText.Get("按 KunGal 的 SFW / NSFW 分类展示搜索与标签结果。");
    }

    protected override void Unavailable()
    {
        Policy.Set(false);
        Message = UiText.Get("内容设置未能读取，本次隐藏 NSFW；原文件保留。");
    }

    public Task ChangeAsync(bool showNsfw)
    {
        if (!CanChange || showNsfw == ShowNsfw) return Task.CompletedTask;
        Message = UiText.Get("正在保存…");
        return WriteAsync(new(showNsfw), () => Policy.Set(showNsfw));
    }

    protected override async Task SaveAsync(CatalogBrowsePreference value)
    {
        try
        {
            await Store.SaveAsync(value);
            Message = UiText.Get("已保存；搜索与标签结果已重置。");
        }
        catch (Exception)
        {
            Message = UiText.Get("设置未能保存，仅本次有效；原文件保留。请重试。");
        }
    }
}
