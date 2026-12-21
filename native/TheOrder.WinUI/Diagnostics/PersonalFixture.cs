using TheOrder.Presentation;

namespace TheOrder.WinUI;

internal static class PersonalFixture
{
    internal static object Evidence(MainWindow shell)
    {
        var settings = shell.Settings.NextMoe.Settings;
        var preview = shell.Settings.NextMoe.Preview;
        return new
        {
            mode = shell.Settings.NextMoe.Status?.Mode.ToString(),
            shell.Settings.NextMoe.Status?.NeedsLogin,
            TimeDirection = (int)settings.Playtime,
            StateDirection = (int)settings.State,
            FolderDirection = (int)settings.Folders,
            settings.ReadRatings,
            shell.Settings.NextMoe.Automatic,
            shell.Settings.NextMoe.HasPending,
            HasPreview = preview is not null,
            PreviewSummary = preview is null
                ? ""
                : $"本地 {preview.LocalCount} 条，云端 {preview.CloudCount} 条；{preview.Rows.Length} 个项目，{preview.Rows
                    .Count(x => x.Conflict)} 个需核对。",
            shell.Settings.NextMoe.Message,
            rows = preview?.Rows.Select(row => new
            {
                row.Title,
                Values = "本地：" + row.LocalValue + "　云端：" + row.CloudValue,
                Explanation = (row.Conflict ? "需要选择 · " : "") + row.Explanation,
                Choice = (int)row.DefaultChoice(preview.Settings)
            }) ?? []
        };
    }

    internal static async Task RunAsync(MainWindow shell, string? action)
    {
        if (!Program.TestFlag("PERSONAL_FIXTURE")
            || !Program.Flag("DIAGNOSTICS") || !Program.Flag("ONLINE_FIXTURE"))
            throw new InvalidOperationException("Synthetic-only personal fixture required.");
        await shell.Navigate(WorkspacePage.Settings);
        switch (action)
        {
            case "login":
                await shell.Settings.NextMoe.LoginAsync();
                break;
            case "sync":
                await shell.Settings.NextMoe.AutomaticAsync();
                break;
            case "preview":
                await shell.Settings.NextMoe.PreviewAsync(shell.Settings.NextMoe.Settings with
                {
                    Playtime = PersonalSyncDirection.Upload,
                    State = PersonalSyncDirection.Bidirectional,
                    ReadRatings = true
                });
                break;
            case "apply":
                await shell.Settings.NextMoe.ApplyAsync();
                break;
            case "logout":
                await shell.Settings.NextMoe.LogoutAsync();
                break;
            case "anonymous":
                await shell.Settings.NextMoe.SelectModeAsync(0);
                break;
            default: throw new InvalidOperationException("Unsupported personal fixture action.");
        }
    }
}
