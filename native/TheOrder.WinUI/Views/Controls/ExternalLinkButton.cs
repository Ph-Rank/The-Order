using Microsoft.UI.Xaml.Automation;

namespace TheOrder.WinUI.Views;

public sealed class ExternalLinkButton : HyperlinkButton
{
    public ExternalLinkButton()
    {
        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["ExternalLinkButtonStyle"];
        AutomationProperties.SetHelpText(this, UiText.Get("在浏览器中打开"));
    }

    internal static async Task OpenBangumiSubjectAsync(string url, string failure)
    {
        if (!BangumiRelationIdentityResolver.TryReferenceId(url, out var id) || url != "https://bgm.tv/subject/" + id
            || !await Windows.System.Launcher.LaunchUriAsync(new Uri(url)))
            throw new InvalidOperationException(failure);
    }

    internal static async Task OpenAniListAsync(string url)
    {
        if (!AniListReference.TryParse(url, out var parsed) || parsed!.MyAnimeList ||
            !await Windows.System.Launcher.LaunchUriAsync(new Uri(url)))
            throw new InvalidOperationException();
    }

    internal static async Task OpenMusicBrainzAsync(string url)
    {
        if (!MusicBrainzReference.TryParse(url, out _) || !await Windows.System.Launcher.LaunchUriAsync(new Uri(url)))
            throw new InvalidOperationException("MusicBrainz 原站暂时无法打开。");
    }
}
