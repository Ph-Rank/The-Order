using Microsoft.UI.Xaml.Automation;
using TheOrder.Application.Playground;

namespace TheOrder.WinUI.Views;

public sealed partial class PlaygroundView
{
    private bool generationDirty, generationSync;

    private void BindBudgetSlider(string title, string unit, Slider slider)
    {
        var value = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var badge = new Border
        {
            Child = value,
            Padding = new Thickness(8, 4, 8, 4),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1)
        };
        var header = new Grid { ColumnSpacing = 8 };
        header.DefineColumns(ResponsiveGrid.Star, GridLength.Auto);
        var label = Label(title, 13);
        label.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(label);
        Grid.SetColumn(badge, 1);
        header.Children.Add(badge);
        slider.Header = header;
        void SyncValue() { value.Text = slider.Value.ToString("N0") + " " + unit; }
        slider.ValueChanged += (_, _) =>
        {
            SyncValue();
            if (!generationSync)
            {
                generationDirty = true;
                UpdateActions();
            }
        };
        AutomationProperties.SetName(slider, title + "，" + unit);
        ToolTipService.SetToolTip(badge, slider.Minimum.ToString("N0") + " – " + slider.Maximum
            .ToString("N0") + " " + unit);
        SyncValue();
    }

    private void SyncGenerationSettings()
    {
        if (!generationDirty)
        {
            generationSync = true;
            try
            {
                var value = service.Snapshot.Settings;
                generationOutput.Value = value.MaximumOutputTokens;
                generationContext.Value = value.MaximumContextCharacters;
                generationTimeout.Value = value.TimeoutSeconds;
            }
            finally
            {
                generationSync = false;
            }
        }
        var reply = SelectedConversationId is { } id
            ? service.Snapshot.NewestFirst(id).FirstOrDefault(m => m.Role == "assistant") : null;
        generationUsage.Visibility = reply is null ? Visibility.Collapsed : Visibility.Visible;
        if (reply is null)
        {
            generationUsage.Text = "";
            ToolTipService.SetToolTip(generationUsage, null);
        }
        else
        {
            // A model switch changes future requests, never the price identity
            // of the latest reply. Its own saved request costs take precedence.
            var usage = reply.Usage;
            var cost = PlaygroundPricing.ForMessage(reply);
            generationUsage.Text = "最近回复：输入 " + (usage?.InputTokens?.ToString("N0") ?? "未知")
                + " · 输出 " + (usage?.OutputTokens?.ToString("N0") ?? "未知")
                + (usage?.Searches is { } searches ? " · 搜索 " + searches : "")
                + (usage?.Fetches is { } fetches ? " · 读取网页 " + fetches : "")
                + "\n" + (reply.Provider == PlaygroundProviderKind.ChatGPT
                    ? "使用 ChatGPT 额度"
                    : PlaygroundCostEstimate.Format(cost));
            ToolTipService.SetToolTip(generationUsage, cost.Notice);
            AutomationProperties.SetName(generationUsage, generationUsage.Text);
        }
    }

    private async Task SaveGenerationSettingsAsync()
    {
        if (!generationDirty || service.IsGenerating) return;
        var current = service.Snapshot.Settings;
        await service.ConfigureAsync(current with
        {
            MaximumOutputTokens = Number(generationOutput.Value, current.MaximumOutputTokens, 128, 65536),
            MaximumContextCharacters = Number(generationContext.Value, current.MaximumContextCharacters, 2000, 1000000),
            TimeoutSeconds = Number(generationTimeout.Value, current.TimeoutSeconds, 10, 1800)
        }, lifetime.Token);
        generationDirty = false;
        SyncGenerationSettings();
        ReportNotice?.Invoke("生成设置已保存。", InfoBarSeverity.Success);
    }
}
