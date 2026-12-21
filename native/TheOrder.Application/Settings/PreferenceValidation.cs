using System.Text;

namespace TheOrder.Application;

public static class PreferenceValidation
{
    public static readonly string[] Statuses = ["all", .. TheOrder.Domain.GameProgress.Ordered];

    public static void Validate(ClientPreferences preferences)
    {
        if (!Enum.IsDefined(preferences.Theme) || preferences.Layout is not ("grid" or "list") ||
            LibraryChoice.IndexOf(LibraryIndex.SortOptions, preferences.Sort) < 0 || preferences.Filters.Length > 50)
            throw new InvalidDataException(UiText.Get("界面偏好格式不正确。"));

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var saved in preferences.Filters)
        {
            if (saved == null || string.IsNullOrWhiteSpace(saved.Name) || saved.Name.Length > 80 ||
                saved.Name.Any(char.IsControl) || string.IsNullOrEmpty(saved.Id) || saved.Id.Length > 80 ||
                !ids.Add(saved.Id) || !names.Add(saved.Name.Normalize(NormalizationForm.FormKC).ToLowerInvariant()))
                throw new InvalidDataException(UiText.Get("常用筛选名称无效或重复。"));

            var query = saved.Query;
            if (query == null || LibraryChoice.IndexOf(LibraryIndex.ViewOptions, query.View) < 0 ||
                LibraryChoice.IndexOf(LibraryIndex.SortOptions, query.Sort) < 0 || !Statuses.Contains(query.Status) ||
                query.Text is not { Length: <= 1000 } || query.Category is not { Length: <= 200 } ||
                query.Tag is not { Length: <= 200 } || query.MinRating is not { Length: <= 10 } ||
                query.MinimumRating() is < 0 or > 10)
                throw new InvalidDataException(UiText.Get("常用筛选条件格式不正确。"));
        }
    }
}
