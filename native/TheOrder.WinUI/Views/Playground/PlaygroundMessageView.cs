using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using TheOrder.Application.Playground;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

// Public for the native DataTemplate; the item itself is an internal UI model.
// Only the active message changes during streaming. A completed message is
// parsed once, with no image registry and no browser-powered Markdown.
public sealed class PlaygroundMessageView : UserControl, IDisposable
{
    private readonly StackPanel root = new()
    {
        Spacing = 10,
        MaxWidth = 860,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Margin = new Thickness(0, 16, 0, 22)
    };
    private readonly TextBlock heading = new()
    {
        FontSize = 13,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1
    };
    private readonly StackPanel body = new() { Spacing = 12 };
    private readonly StackPanel messageContent = new() { Spacing = 8 };
    private readonly TagFlowPanel fileLinks = new()
    {
        HorizontalSpacing = 6,
        VerticalSpacing = 6,
        Visibility = Visibility.Collapsed
    };
    private readonly Border contentSurface = new();
    private readonly Grid messageLine = new() { ColumnSpacing = 8 };
    private readonly Brush transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private readonly TextBlock tail = new()
    {
        FontSize = 15.5,
        LineHeight = 27,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true
    };
    private readonly TextBlock phase = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock usage = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Button copy = new() { FontSize = 12 };
    private readonly Button retry = new()
    {
        FontSize = 12,
        Padding = new Thickness(8, 4, 8, 4),
        Visibility = Visibility.Collapsed
    };
    private readonly HyperlinkButton manageChatGptUsage = new()
    {
        Content = "管理 ChatGPT 用量",
        NavigateUri = new Uri(ChatGptSignInPolicy.Usage),
        FontSize = 12,
        Padding = new Thickness(8, 4, 8, 4),
        Visibility = Visibility.Collapsed
    };
    private readonly StackPanel sources = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Spacing = 10,
        Margin = new Thickness(0, 2, 0, 6)
    };
    private readonly DisclosureBody sourceSection = new();
    private readonly Button sourceToggle = new()
    {
        FontSize = 12,
        Padding = new Thickness(7, 3, 7, 3),
        Visibility = Visibility.Collapsed
    };
    private readonly StackPanel actions = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private PlaygroundMessageItem? item;
    private PlaygroundCitations citations = new([]);
    private PlaygroundSearchSuggestionsView? suggestions;
    private int committed;
    private bool? userLayout;
    private bool themePaintQueued;

    internal int StaticRenders { get; private set; }
    internal int TailUpdates { get; private set; }

    internal object Evidence => new
    {
        message = item?.Message.Id,
        StaticRenders,
        TailUpdates,
        suggestions = suggestions?.State,
        suggestionsInPrivate = suggestions?.InPrivate,
        externalResourcesBlocked = suggestions?.BlockedRequests ?? 0,
        citationLinks = body.Children.OfType<PlaygroundMarkdownView>().Sum(x => x.RenderedCitations),
        citationNumbers = citations.Entries.Where(x => x.Number is not null).Select(x => new
        {
            id = x.Source.Id,
            number = x.Number
        }).ToArray(),
        bodyWidth = body.ActualWidth,
        bodyHeight = body.ActualHeight,
        actualTheme = ActualTheme.ToString(),
        paletteTheme = PlaygroundAppearance.ThemeFor(this).ToString(),
        foregroundColor = PlaygroundAppearance.ColorOf(Foreground),
        bubbleColor = PlaygroundAppearance.ColorOf(contentSurface.Background)
    };

    public PlaygroundMessageView()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Content = root;
        messageContent.Children.Add(fileLinks);
        messageContent.Children.Add(body);
        contentSurface.Child = messageContent;
        messageLine.DefineColumns(ResponsiveGrid.Star, GridLength.Auto);
        messageLine.Children.Add(contentSurface);
        root.Children.Add(heading);
        root.Children.Add(messageLine);
        root.Children.Add(phase);
        copy.Content = PlaygroundAppearance.Icon("\uE8C8", 14);
        copy.Width = copy.Height = copy.MinWidth = copy.MinHeight = 28;
        copy.Padding = new Thickness(0);
        retry.Content = PlaygroundAppearance.IconLabel("\uE72C", "重试", 12);
        PlaygroundAppearance.Apply(copy, "PGIconButton");
        PlaygroundAppearance.Apply(retry);
        PlaygroundAppearance.Apply(sourceToggle);
        sourceSection.Children.Add(sources);
        actions.Children.Add(copy);
        actions.Children.Add(retry);
        actions.Children.Add(sourceToggle);
        root.Children.Add(actions);
        root.Children.Add(usage);
        root.Children.Add(sourceSection);
        actions.Children.Add(manageChatGptUsage);
        sourceToggle.Click += (_, _) =>
        {
            sourceSection.IsExpanded = !sourceSection.IsExpanded;
            if (sourceSection.IsExpanded && sources.Children.Count == 0) PopulateSources();
            UpdateSourceToggle();
        };
        AutomationProperties.SetName(copy, "复制这条消息");
        AutomationProperties.SetName(retry, "手动重试这轮回复");
        copy.Click += (_, _) =>
        {
            if (item is not null) PlaygroundMarkdownView.Copy(item.Message.Text);
        };
        retry.Click += async (_, _) =>
        {
            if (item is not null)
            {
                try
                {
                    await item.Retry(item.Message.ConversationId);
                }
                catch { }
            }
        };
        DataContextChanged += (_, _) => Bind(DataContext as PlaygroundMessageItem);
        Loaded += (_, _) =>
        {
            if (item is null) Bind(DataContext as PlaygroundMessageItem);
            QueuePaint();
        };
        ActualThemeChanged += (_, _) => QueuePaint();
        Unloaded += (_, _) => Dispose();
    }

    private void Bind(PlaygroundMessageItem? value)
    {
        if (ReferenceEquals(item, value)) return;
        if (item is not null) item.Changed -= Update;
        item = value;
        if (item is null)
        {
            ClearSuggestions();
            fileLinks.Children.Clear();
            body.Children.Clear();
            sources.Children.Clear();
            sourceSection.IsExpanded = false;
            citations = new([]);
            tail.Text = "";
            return;
        }
        item.Changed += Update;
        Update(null);
    }

    private void Update(PlaygroundMessage? previous)
    {
        if (item is null) return;
        var message = item.Message;
        // Rows are reused by position. A deletion can put a different message
        // into the very same row, even without a new DataContext.
        if (previous?.Id != message.Id || previous.Role != message.Role)
        {
            previous = null;
            sourceSection.IsExpanded = false;
            ClearSuggestions();
        }

        UpdateProgress(message);
        bool sameSources = previous?.Sources == message.Sources;
        if (sameSources && previous?.Status == PlaygroundMessageStatus.Generating &&
            message.Status == PlaygroundMessageStatus.Generating)
        {
            // Keep committed paragraphs and text selection while tokens arrive.
            if (message.Text != previous.Text) Stream(message.Text, previous.Text);
            return;
        }

        UpdateHeader(message);
        if (previous?.Attachments != message.Attachments) ShowFiles(message);
        if (!sameSources || previous?.Status != message.Status || previous.Text != message.Text)
        {
            SetBody(message);
            SetSources(message);
        }
        ShowSuggestions(message, previous);
        ShowUsage(message);
    }

    private void UpdateProgress(PlaygroundMessage message)
    {
        bool hasText = message.Text.Length > 0;
        body.Visibility = VisibilityFor.When(hasText);
        contentSurface.Visibility = VisibilityFor.When(hasText || !message.Attachments.IsDefaultOrEmpty);
        copy.IsEnabled = hasText;
        phase.Text = message.Status switch
        {
            PlaygroundMessageStatus.Generating => message.Activities.LastOrDefault() ?? "正在回复…",
            PlaygroundMessageStatus.Complete => CompletionNotice(message),
            _ => StatusLabel(message.Status) + (string.IsNullOrWhiteSpace(message.Error)
                ? "；已接收内容未作为完整回复。"
                : " · " + message.Error)
        };
        phase.Visibility = VisibilityFor.When(!string.IsNullOrWhiteSpace(phase.Text));
    }

    private void ShowFiles(PlaygroundMessage message)
    {
        fileLinks.Children.Clear();
        fileLinks.Visibility = message.Attachments.IsDefaultOrEmpty ? Visibility.Collapsed : Visibility.Visible;
        foreach (var file in message.Attachments)
        {
            var preview = PlaygroundView.AttachmentPreviewButton(file);
            preview.Click += async (_, _) =>
            {
                try
                {
                    await PlaygroundAttachmentPreview.ShowAsync(XamlRoot,
                        PlaygroundAppearance.ThemeFor(this), file);
                }
                catch { }
            };
            fileLinks.Children.Add(preview);
        }
    }

    private void UpdateHeader(PlaygroundMessage message)
    {
        bool user = message.Role == "user";
        SetRoleLayout(user);
        Paint();
        var created = message.CreatedAt.ToLocalTime();
        string time = created.ToString("HH:mm");
        heading.Text = user
            ? "你  ·  " + time
            : string.IsNullOrWhiteSpace(message.Model) ? time : message.Model + "  ·  " + time;
        ToolTipService.SetToolTip(heading, heading.Text);
        ToolTipService.SetToolTip(contentSurface, user
            ? "你的消息 · " + created.ToString("MM-dd HH:mm")
            : null);
        AutomationProperties.SetName(this, (user ? "用户消息" : "助手回复") + "，" + StatusLabel(message.Status) + (user
            ? "，" + time
            : ""));
        bool chatGptLimit = !user && message.Provider == PlaygroundProviderKind.ChatGPT
            && message.Error?.Contains(ChatGptSignInPolicy.UsageLimitMessage, StringComparison.Ordinal) == true;
        manageChatGptUsage.Visibility = VisibilityFor.When(chatGptLimit);
        retry.Visibility = VisibilityFor.When(!user && !chatGptLimit && message.Status is
            PlaygroundMessageStatus.Failed or PlaygroundMessageStatus.Cancelled or PlaygroundMessageStatus.Interrupted);
    }

    private void SetBody(PlaygroundMessage message)
    {
        body.Children.Clear();
        committed = 0;
        tail.Text = "";
        citations = new(message.Sources);
        if (message.Status == PlaygroundMessageStatus.Generating)
        {
            body.Children.Add(tail);
            if (message.Text.Length > 0) Stream(message.Text, "");
            return;
        }
        if (message.Text.Length > 0) body.Children.Add(Markdown(message.Text));
        StaticRenders++;
    }

    private void ShowSuggestions(PlaygroundMessage message, PlaygroundMessage? previous)
    {
        var html = message.SearchSuggestionsHtml;
        if (message.Status == PlaygroundMessageStatus.Generating ||
            message.Retention != PlaygroundRetention.SessionOnly || string.IsNullOrWhiteSpace(html))
        {
            ClearSuggestions();
            return;
        }
        if (suggestions is not null && previous?.SearchSuggestionsHtml == html) return;

        ClearSuggestions();
        suggestions = new PlaygroundSearchSuggestionsView(html, OpenSuggestionAsync);
        root.Children.Insert(2, suggestions);
    }

    private void ShowUsage(PlaygroundMessage message)
    {
        if (message.Usage is null && message.Cost is null)
        {
            usage.Text = "";
            usage.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(usage, null);
        }
        else
        {
            var cost = PlaygroundPricing.ForMessage(message);
            string tokens = Usage(message.Usage);
            usage.Text = (tokens.Length == 0 ? "" : tokens + " · ") +
                (message.Provider == PlaygroundProviderKind.ChatGPT
                ? "ChatGPT 额度"
                : PlaygroundCostEstimate.Format(cost));
            usage.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(usage, cost.Notice);
            AutomationProperties.SetName(usage, usage.Text);
        }
    }

    private void SetSources(PlaygroundMessage message)
    {
        // Build the full list only when opened. Its numbers come from the
        // rendered Markdown, so never reuse it across a new body or row.
        sources.Children.Clear();
        bool available = message.Role != "user" && !message.Sources.IsEmpty &&
            message.Status != PlaygroundMessageStatus.Generating;
        sourceToggle.Visibility = VisibilityFor.When(available);
        if (!available)
        {
            sourceSection.IsExpanded = false;
            return;
        }
        UpdateSourceToggle();
        if (sourceSection.IsExpanded) PopulateSources();
    }

    private void PopulateSources()
    {
        foreach (var group in citations.Entries.GroupBy(x => x.Source.Kind))
        {
            sources.Children.Add(new TextBlock
            {
                Text = SourceKind(group.Key),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            foreach (var entry in group) sources.Children.Add(SourceRow(entry));
        }
    }

    private StackPanel SourceRow(PlaygroundCitationEntry entry)
    {
        var source = entry.Source;
        var row = new StackPanel { Spacing = 2 };
        var link = new Button
        {
            Content = new TextBlock
            {
                Text = (entry.Number is { } number ? number + ". " : "") + source.Title,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 740
            },
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0)
        };
        PlaygroundAppearance.Apply(link);
        link.Click += async (_, _) =>
        {
            try
            {
                if (item is not null && item.Message.Sources.Contains(source)) await item.OpenSource(source);
            }
            catch { }
        };
        AutomationProperties.SetName(link, "打开来源：" + source.Title);
        row.Children.Add(link);
        if (source.At is { } at)
            row.Children.Add(new TextBlock
            {
                Text = at.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                FontSize = 12
            });
        if (!string.IsNullOrWhiteSpace(source.Quote))
            row.Children.Add(new TextBlock
            {
                Text = source.Quote,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        return row;
    }

    private void SetRoleLayout(bool user)
    {
        if (userLayout == user) return;
        userLayout = user;
        heading.HorizontalAlignment = actions.HorizontalAlignment = user
            ? HorizontalAlignment.Right
            : HorizontalAlignment.Left;
        contentSurface.HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        contentSurface.MaxWidth = user ? 720 : double.PositiveInfinity;
        contentSurface.CornerRadius = user ? new CornerRadius(8) : new CornerRadius(0);
        contentSurface.Padding = user ? new Thickness(16, 10, 16, 10) : new Thickness(0);
        heading.Visibility = user ? Visibility.Collapsed : Visibility.Visible;
        root.Margin = user ? new Thickness(0, 10, 0, 10) : new Thickness(0, 12, 0, 20);
        root.Spacing = user ? 8 : 10;
        if (user)
        {
            root.Children.Remove(actions);
            Grid.SetColumn(actions, 1);
            messageLine.Children.Add(actions);
            actions.VerticalAlignment = VerticalAlignment.Center;
        }
        else
        {
            messageLine.Children.Remove(actions);
            root.Children.Remove(actions);
            Grid.SetColumn(actions, 0);
            int phaseAt = root.Children.IndexOf(phase);
            root.Children.Insert(Math.Min(phaseAt + 1, root.Children.Count), actions);
            actions.VerticalAlignment = VerticalAlignment.Top;
        }
    }

    private void Paint()
    {
        Foreground = PlaygroundAppearance.Brush(this, "PGTextBrush");
        heading.Foreground = PlaygroundAppearance.Brush(this, "PGSecondaryBrush");
        phase.Foreground = usage.Foreground = PlaygroundAppearance.Brush(this, "PGSecondaryBrush");
        contentSurface.Background = item?.Message.Role == "user"
            ? PlaygroundAppearance.Brush(this, "PGUserBubbleBrush")
            : transparent;
    }

    private void QueuePaint()
    {
        if (themePaintQueued) return;
        themePaintQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            themePaintQueued = false;
            if (IsLoaded) Paint();
        });
    }

    private void UpdateSourceToggle()
    {
        bool sourcesOpen = sourceSection.IsExpanded;
        sourceToggle.Content = PlaygroundAppearance
            .IconLabel("\uE71B", (sourcesOpen ? "收起来源 " : "信息来源 ") + (item?.Message.Sources.Length ?? 0), 12);
        AutomationProperties.SetName(sourceToggle, sourcesOpen ? "收起本次信息来源" : "展开本次信息来源");
    }

    internal void RefreshTheme() => Paint();

    private void Stream(string value, string previous)
    {
        if (!value.StartsWith(previous, StringComparison.Ordinal))
        {
            body.Children.Clear();
            body.Children.Add(tail);
            committed = 0;
            citations = new(item?.Message.Sources ?? []);
        }
        int boundary = SafeBoundary(value, committed);
        if (boundary > committed)
        {
            body.Children.Insert(body.Children.Count - 1, Markdown(value[committed..boundary]));
            committed = boundary;
        }
        tail.Text = value[committed..];
        TailUpdates++;
    }

    private PlaygroundMarkdownView Markdown(string text) => new(text, OpenLinkAsync, citations, item?.OpenSource);

    // Commit complete paragraphs only outside a fenced block. The unfinished
    // tail stays plain selectable text; it is never reparsed per token.
    private static int SafeBoundary(string value, int start)
    {
        bool fenced = false;
        char delimiter = '\0';
        int boundary = start;
        for (int line = start; line < value.Length;)
        {
            int end = value.IndexOf('\n', line);
            if (end < 0) break;
            var text = value.AsSpan(line, end - line).Trim();
            if (text.StartsWith("```", StringComparison.Ordinal) || text.StartsWith("~~~", StringComparison.Ordinal))
            {
                if (!fenced)
                {
                    fenced = true;
                    delimiter = text[0];
                }
                else if (text[0] == delimiter) fenced = false;
            }
            if (!fenced && text.Length == 0) boundary = end + 1;
            line = end + 1;
        }
        return boundary;
    }

    private Task OpenLinkAsync(string url)
    {
        if (item is null || !PlaygroundMarkdownView.Allowed(url)) return Task.CompletedTask;
        var source = item.Message.Sources.FirstOrDefault(s => s.Kind == PlaygroundSourceKind.Web && s.Url == url);
        // Arbitrary model-authored URLs are not promoted to verified citations.
        return source is null ? Task.CompletedTask : item.OpenSource(source);
    }

    private Task OpenSuggestionAsync(string url) => item is null ||
        !PlaygroundMarkdownView.Allowed(url) ? Task.CompletedTask
        : item.OpenSource(new("google-search-suggestion", PlaygroundSourceKind.Web, "Google 搜索建议")
        {
            Url = url,
            Retention = PlaygroundRetention.SessionOnly
        });

    private static string Usage(PlaygroundUsage? usage) =>
        usage is null ? "" : "输入 " + Number(usage.InputTokens) + " · 输出 " + Number(usage.OutputTokens)
        + (usage.Searches is { } searches
            ? " · 搜索 " + searches
            : "") + (usage.Fetches is { } fetches ? " · 读取网页 " + fetches : "");

    private static string Number(long? value) => value is { } number ? number.ToString("N0") : "未知";

    private static string CompletionNotice(PlaygroundMessage message)
    {
        // These are host-authored coverage notices, not model reasoning or
        // ordinary progress. Keep them visible after a successful reply.
        var notices = message.Activities.Where(x => x is "较早图片本轮未再次读取。" or "较早图片本轮未再次读取"
            or "本轮优先讨论手动附件，未执行独立 Google 公开检索。").Distinct().ToList();
        if (message.Retention == PlaygroundRetention.SessionOnly)
            notices.Insert(0, "公开检索原始答复 · 仅本次会话显示，不进入长期记忆。");
        return string.Join("\n", notices);
    }

    internal static string StatusLabel(PlaygroundMessageStatus value) => value switch
    {
        PlaygroundMessageStatus.Generating => "生成中",
        PlaygroundMessageStatus.Complete => "完成",
        PlaygroundMessageStatus.Cancelled => "已停止",
        PlaygroundMessageStatus.Interrupted => "已中断",
        _ => "未完成"
    };

    private static string SourceKind(PlaygroundSourceKind value) => value switch
    {
        PlaygroundSourceKind.LocalRecord => "本地记录",
        PlaygroundSourceKind.ChatMessage => "历史聊天",
        PlaygroundSourceKind.Memory => "偏好记忆",
        PlaygroundSourceKind.Attachment => "附件快照",
        _ => "网页来源"
    };

    private void ClearSuggestions()
    {
        if (suggestions is null) return;
        root.Children.Remove(suggestions);
        suggestions.Dispose();
        suggestions = null;
    }

    public void Dispose() => Bind(null);
}
