using System.Text.RegularExpressions;
using TheOrder.Application.Playground;

namespace TheOrder.Platform.Windows;

// Only the projection and the single outstanding screenshot cross the native
// boundary. Access is serialized by the same gate as conversation changes.
internal sealed partial class WindowsGameChat
{
    private byte[] EncodeLine(PlaygroundMessage message)
    {
        if (renderedLines.TryGetValue(message.Id, out var cached) && ReferenceEquals(cached.Message, message))
            return cached.Wire;
        string text = message.Text;
        var used = new List<PlaygroundSource>();
        text = Regex.Replace(text, @"\[\[([A-Za-z0-9_-]+)\]\]", match =>
        {
            var source = message.Sources.FirstOrDefault(s => s.Id == match.Groups[1].Value);
            if (source is null) return "";
            int index = used.FindIndex(s => s.Id == source.Id);
            if (index < 0)
            {
                index = used.Count;
                used.Add(source);
            }
            return "[" + (index + 1) + "]";
        });
        if (used.Count > 0)
            text += "\n\n" + string.Join("\n",
                used.Select((s, i) => (i + 1) + ". " + s.Title +
                    (s.Kind == PlaygroundSourceKind.Web ? "  " + s.Url : "")));
        string meta = message.Error ?? (message.Status == PlaygroundMessageStatus.Generating ? "正在回复…" : "");
        var line = new GameChatLine(message.Role, text, meta);
        var encoded = GameChatWire.EncodeLine(format?.Invoke(line) ?? line);
        renderedLines[message.Id] = (message, encoded);
        return encoded;
    }

    private void Publish()
    {
        var snapshot = service?.Snapshot;
        var options = CurrentOptions(service);
        var messages = snapshot?.NewestFirst(conversation).Take(32).Reverse().ToArray() ?? [];
        var retained = messages.Select(message => message.Id).ToHashSet();
        foreach (var id in renderedLines.Keys.Where(id => !retained.Contains(id)).ToArray())
            renderedLines.Remove(id);
        var lines = messages.Select(EncodeLine).ToArray();
        var state = new GameChatState(status, options?.Model ?? "选择模型", options?.ReasoningEffort ?? "high", Busy,
            options is not null && service!.Capabilities(options.Provider, options.Endpoint, options.Model).ImageInput,
            options?.Search != PlaygroundSearchMode.Off, options?.Spoiler != PlaygroundSpoilerMode.Full,
            models.Select(m => m.Source.Provider + " · " + m.Label).ToArray(), lines);
        GameChatWire.Write(projection, state);
        int length = checked((int)projection.Length);
        View.Write(ChatHeader.Sequence, ++sequence);
        Thread.MemoryBarrier();
        View.WriteArray(GameChatWire.State, projection.GetBuffer(), 0, length);
        View.Write(ChatHeader.Length, length);
        Thread.MemoryBarrier();
        View.Write(ChatHeader.Sequence, ++sequence);
        published = Environment.TickCount64;
        dirty = false;
    }

    private static readonly byte[] zeros = new byte[64 * 1024];

    private void ClearPixels(int length)
    {
        if (length is > 0 and <= GameChatWire.PixelBytes)
            for (int offset = 0; offset < length; offset += zeros.Length)
                View.WriteArray(GameChatWire.Pixels + offset, zeros, 0, Math.Min(zeros.Length, length - offset));
        View.Write(ChatHeader.PixelLength, 0);
    }

    private async Task<PlaygroundAttachment> CaptureAsync(CancellationToken token)
    {
        int requested, pid;
        long created;
        long began = Environment.TickCount64;
        lock (gate)
        {
            Check();
            pid = View.ReadInt32(ChatHeader.Pid);
            created = View.ReadInt64(ChatHeader.Created);
            requested = View.ReadInt32(ChatHeader.CaptureRequest) + 1;
            View.Write(ChatHeader.CaptureStatus, 0);
            View.Write(ChatHeader.CaptureRequest, requested);
        }
        try
        {
            while (Environment.TickCount64 - began < 3500)
            {
                await Task.Delay(35, token).ConfigureAwait(false);
                Check();
                byte[] pixels;
                int width, height;
                lock (gate)
                {
                    if (View.ReadInt32(ChatHeader.Pid) != pid || View.ReadInt64(ChatHeader.Created) != created)
                        throw new OperationCanceledException();
                    if (View.ReadInt32(ChatHeader.CaptureAck) != requested) continue;
                    width = View.ReadInt32(ChatHeader.Width);
                    height = View.ReadInt32(ChatHeader.Height);
                    int length = View.ReadInt32(ChatHeader.PixelLength);
                    if (View.ReadInt32(ChatHeader.CaptureStatus) != 1 ||
                        width is < 1 or > 1600 || height is < 1 or > 1600 ||
                        length != (long)width * height * 4 || length > GameChatWire.PixelBytes ||
                        View.ReadInt64(ChatHeader.CapturedAt) < began)
                        throw new GameFrameUnavailableException();
                    pixels = new byte[length];
                    View.ReadArray(GameChatWire.Pixels, pixels, 0, length);
                    ClearPixels(length);
                }
                try
                {
                    return await WindowsPlaygroundAttachments.EncodeGameFrameAsync(pixels, width,
                        height, token).ConfigureAwait(false);
                }
                finally
                {
                    Array.Clear(pixels);
                }
            }
            throw new GameFrameUnavailableException();
        }
        finally
        {
            lock (gate)
            {
                if (View.ReadInt32(ChatHeader.CaptureRequest) == requested)
                {
                    View.Write(ChatHeader.CaptureRequest, requested + 1);
                    Thread.MemoryBarrier();
                    View.Write(ChatHeader.CaptureAck, requested + 1);
                    SpinWait.SpinUntil(() => View.ReadInt32(ChatHeader.CaptureWriter) == 0,
                        TimeSpan.FromMilliseconds(100));
                    View.Write(ChatHeader.CaptureAck, requested + 1);
                    ClearPixels(View.ReadInt32(ChatHeader.PixelLength));
                }
            }
        }
    }

    private sealed class GameFrameUnavailableException : Exception;
}
