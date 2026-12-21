namespace TheOrder.Application.Playground;

// Automatic frames are transient, unlike explicitly attached documents. Apply
// this projection to saves, exports and old-turn context, not to the live turn.
public static class PlaygroundGameFrames
{
    public static PlaygroundAttachment WithoutPixels(PlaygroundAttachment a) => !a.IsGameFrame ? a :
        new(a.Name, "当轮游戏画面已释放，未保存图像；不能从此记录重新读取画面。") { IsGameFrame = true };

    public static ImmutableArray<PlaygroundAttachment> WithoutPixels(ImmutableArray<PlaygroundAttachment> values)
        => values.Any(static attachment => attachment.IsGameFrame)
            ? values.Select(WithoutPixels).ToImmutableArray()
            : values;
}
