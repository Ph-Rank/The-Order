namespace TheOrder.Presentation;

public static class ShellNavigationPolicy
{
    public static string? ParentGameId(WorkspacePage page, string? selectedId, string? installationGameId) =>
        page == WorkspacePage.Installations ? installationGameId : selectedId;

    public static bool CanGoBack(WorkspacePage page, bool browsingDiscovery = false) =>
        Parent(page) is not null || page == WorkspacePage.Online && browsingDiscovery;

    public static WorkspacePage? Parent(WorkspacePage page, WorkspacePage detailsParent = WorkspacePage.Library) =>
        page switch
        {
            WorkspacePage.Details => detailsParent is WorkspacePage.Statistics or WorkspacePage.Playground
                ? detailsParent
                : WorkspacePage.Library,
            WorkspacePage.Import or WorkspacePage.Recognition => WorkspacePage.Library,
            WorkspacePage.Installations => WorkspacePage.Details,
            _ => null
        };
}
