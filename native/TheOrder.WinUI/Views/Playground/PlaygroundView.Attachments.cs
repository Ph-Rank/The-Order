using System.Collections.Immutable;
using TheOrder.Application.Playground;

namespace TheOrder.WinUI.Views;

public sealed partial class PlaygroundView
{
    // Each chip has its own identity even when the same file is picked twice.
    private sealed class AttachmentDraft(PlaygroundAttachment snapshot)
    {
        public PlaygroundAttachment Snapshot { get; } = snapshot;
    }

    private ImmutableArray<AttachmentDraft> renderedAttachments;
    private Func<CancellationToken, Task<ImmutableArray<PlaygroundAttachment>>>? pickAttachments;
    private bool pickingAttachments;

    public Func<CancellationToken, Task<ImmutableArray<PlaygroundAttachment>>>? PickAttachments
    {
        get => pickAttachments;
        set
        {
            pickAttachments = value;
            attach.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
            UpdateActions();
        }
    }

    private void StoreFiles(ConversationDraft owner, ImmutableArray<AttachmentDraft> files)
    {
        owner.Files = files;
        if (activeDraft == owner)
        {
            RenderDraftFiles();
            UpdateActions();
        }
    }

    private async Task PickFilesAsync()
    {
        if (pickingAttachments || pickAttachments is not { } picker || !initialized) return;
        var origin = activeDraft;
        pickingAttachments = true;
        UpdateActions();
        try
        {
            var files = await picker(lifetime.Token);
            if (disposed || files.IsDefaultOrEmpty) return;
            await EnqueueAttachmentsAsync(origin, files);
        }
        finally
        {
            pickingAttachments = false;
            if (!disposed) UpdateActions();
        }
    }

    private async Task EnqueueAttachmentsAsync(ConversationDraft origin, ImmutableArray<PlaygroundAttachment> files)
    {
        if (disposed || files.IsDefaultOrEmpty) return;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (origin.Id is { } id && !service.Snapshot.Conversations.Any(x => x.Id == id)) return;
            var current = origin.Files;
            if (files.Length > PlaygroundAttachmentRules.MaximumFiles - current.Length)
            {
                ShowError("最多添加 4 个附件。本次未添加，原有草稿已保留。");
                return;
            }
            var snapshots = current.Select(x => x.Snapshot).Concat(files).ToImmutableArray();
            try
            {
                await Task.Run(() => PlaygroundAttachmentRules.Validate(snapshots), lifetime.Token);
            }
            catch (ArgumentException error)
            {
                if (!disposed) ShowError(error.Message + " 原有草稿已保留。");
                return;
            }
            if (disposed || origin.Id is { } target && !service.Snapshot.Conversations.Any(x => x.Id == target))
                return;
            if (origin.Files != current) continue;
            StoreFiles(origin, current.AddRange(files.Select(x => new AttachmentDraft(x))));
            return;
        }
        ShowError("附件草稿刚有变化，请重新添加；原有内容保持不变。");
    }

    private void RenderDraftFiles()
    {
        var owner = activeDraft;
        var files = owner.Files;
        if (files == renderedAttachments) return;
        renderedAttachments = files;
        draftFiles.Children.Clear();
        draftFiles.Visibility = files.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        draftFiles.Margin = files.IsEmpty ? new Thickness(0) : new Thickness(0, 0, 0, 8);
        foreach (var file in files)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
            var preview = AttachmentPreviewButton(file.Snapshot);
            preview.Click += async (_, _) =>
                await RunAsync(() => PlaygroundAttachmentPreview.ShowAsync(XamlRoot, PaletteTheme, file.Snapshot));
            var remove = new Button
            {
                Content = PlaygroundAppearance.Icon("\uE711", 12),
                Width = 26,
                Height = 28,
                MinWidth = 26,
                MinHeight = 28,
                Padding = new Thickness(0)
            };
            PlaygroundAppearance.Apply(remove, "PGIconButton");
            PlaygroundAppearance.Tip(remove, "移除 " + file.Snapshot.Name);
            remove.Click += (_, _) => StoreFiles(owner, owner.Files.Remove(file));
            row.Children.Add(preview);
            row.Children.Add(remove);
            draftFiles.Children.Add(row);
        }
    }

    internal static Button AttachmentPreviewButton(PlaygroundAttachment file)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (PlaygroundAttachmentRules.IsImage(file))
            content.Children.Add(PlaygroundAttachmentPreview.Thumbnail(file));
        else content.Children.Add(PlaygroundAppearance.Icon("\uE8A5", 14));
        content.Children.Add(new TextBlock
        {
            Text = file.Name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 190,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        });
        var button = new Button { Content = content, Padding = new Thickness(7, 3, 7, 3), MinHeight = 28 };
        PlaygroundAppearance.Apply(button);
        PlaygroundAppearance.Tip(button, "查看 " + file.Name);
        return button;
    }
}
