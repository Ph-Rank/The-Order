using TheOrder.Platform.Windows;
using TheOrder.Presentation;

namespace TheOrder.WinUI;

// Editors belong to the window, not to the lifetime of the visual settings page.
// Close policy is needed even before the library (or any page) can open.
internal sealed class WindowSettings(WindowsClosePreference closeAction)
{
    public required string DataDirectory { get; init; }
    public required LanguageSettings Languages { get; init; }
    public required ContentLanguageSettings ContentLanguages { get; init; }
    public required GlobalLaunchSettings LaunchDefaults { get; init; }
    public required CatalogBrowseSettings Browsing { get; init; }
    public required IPreferenceStore<MaterialPreference> Material { get; init; }
    public required IPreferenceStore<RecognitionPreference> Recognition { get; init; }
    public required AppUpdateViewModel Updates { get; init; }
    public required LibraryBackupViewModel Backups { get; init; }
    public required NextMoeSettingsViewModel NextMoe { get; init; }
    public required BangumiSettingsViewModel Bangumi { get; init; }
    public required VndbSettingsViewModel Vndb { get; init; }
    public bool? ExitOnClose { get; private set; }
    private Task closeWrite = Task.CompletedTask;

    public async Task LoadCloseActionAsync()
    {
        try
        {
            ExitOnClose = await closeAction.ReadAsync();
        }
        catch
        {
            ExitOnClose = null;
        }
    }

    public Task<bool> SaveCloseActionAsync(bool exit)
    {
        if (ExitOnClose is null || !closeWrite.IsCompleted) return Task.FromResult(false);
        var save = SaveAsync();
        closeWrite = save;
        return save;

        async Task<bool> SaveAsync()
        {
            try
            {
                await closeAction.SaveAsync(exit);
            }
            catch
            {
                return false;
            }
            ExitOnClose = exit;
            return true;
        }
    }

    public async Task LoadServicesAsync(OnlineViewModel online)
    {
        await online.CheckCredentialAsync();
        await Updates.ReadReceiptAsync();
        await NextMoe.InitializeAsync();
        await Bangumi.LoadStoredAsync();
        await Vndb.InitializeAsync();
    }

    public Task DrainAsync() => Task.WhenAll(closeWrite, NextMoe.DrainAsync(), Bangumi.DrainAsync(), Vndb.DrainAsync());

    private bool recognitionWritable;
    internal Task RecognitionWrite { get; private set; } = Task.CompletedTask;
    private RecognitionPreference? pendingRecognition;

    internal async Task LoadRecognitionAsync(RecognitionViewModel recognition, Action<string> report)
    {
        try
        {
            var saved = await Recognition.LoadAsync();
            recognition.UseOnline = saved.Preference.UseOnline;
            recognition.IncludePe = saved.Preference.IncludePe;
            if (saved.Warning is not null) report(saved.Warning);
            recognitionWritable = !saved.ReadOnly;
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
            report(UiText.Get("识别设置未能读取，已保留原文件并使用默认选项。"));
        }
    }

    internal void SaveRecognition(RecognitionViewModel recognition, Action<string> report)
    {
        if (!recognitionWritable) return;
        pendingRecognition = new(recognition.UseOnline, recognition.IncludePe);
        if (RecognitionWrite.IsCompleted)
            RecognitionWrite = SavePendingRecognitionAsync(report);
    }

    private async Task SavePendingRecognitionAsync(Action<string> report)
    {
        // Coalesce rapid UI changes. Only the active value and the latest pending value are retained.
        await Task.Yield();
        while (pendingRecognition is { } value)
        {
            pendingRecognition = null;
            try
            {
                await Recognition.SaveAsync(value);
            }
            catch (Exception error)
            {
                App.TraceVisualFailure(error);
                report(UiText.Get("识别选项未保存，请检查资料目录后重试；原文件已保留。"));
            }
        }
    }
}
