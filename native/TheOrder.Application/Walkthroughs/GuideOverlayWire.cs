using System.Buffers.Binary;
using System.Text;

namespace TheOrder.Application;

// The immutable document already owns every route and step. Format it at the
// wire boundary so neither the session nor the renderer needs a second model.
public sealed record GuideOverlayDocument(string Title, string Status = "", WalkthroughDocument? Guide = null,
    GuideFlowLayout? Flow = null, GuideLocalReading? Reading = null);

// Little-endian bounded wire format shared with the native renderer. No object deserialization in a game.
public static class GuideOverlayWire
{
    public const int Version = 4, Magic = 0x31474f54, HeaderBytes = 256, MaximumBytes = 16 * 1024 * 1024;
    public const int MaximumSources = 128;

    public static ArraySegment<byte> Encode(GuideOverlayDocument document, IReadOnlyList<string>? guides = null)
    {
        var guide = document.Guide;
        var routes = guide?.Segments ?? [];
        if (guides?.Count > MaximumSources || routes.Length > 2048)
            throw new InvalidDataException("Overlay collection exceeds limits");
        int steps = 0;
        foreach (var route in routes)
        {
            if (route.Steps.Length > 16384 - steps)
                throw new InvalidDataException("Too many overlay steps");
            steps += route.Steps.Length;
        }
        // Reserve the eight fixed integers plus a short bilingual line. The byte
        // limit below still applies to the complete message, including geometry.
        using var output = new MemoryStream(steps * 80);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);

        var sections = guide?.Sections.ToDictionary(s => s.Key, s => s.Title.Display, StringComparer.Ordinal);
        // This is the wire order. GuideProtocol.hpp reads the same four sections.
        writer.Text(document.Title);
        writer.Text(guide is null ? "" :
            $"来源：{GuideReadingText.SourceName(guide.Summary.Source)} · {guide.Summary.Release}");
        writer.Text(document.Status);
        writer.Write(guides?.Count ?? 0);
        foreach (var source in guides ?? []) writer.Text(source);
        WriteRoutes(writer, sections, routes);
        WriteFlow(writer, document.Flow, routes);
        WriteReading(writer, output, document.Reading);
        writer.Flush();
        if (output.Length > MaximumBytes - HeaderBytes)
            throw new InvalidDataException("Overlay document exceeds limits");
        return new(output.GetBuffer(), 0, checked((int)output.Length));
    }

    private static void Text(this BinaryWriter writer, string value)
    {
        if (value.Length > 32768 || value.Contains('\0'))
            throw new InvalidDataException("Overlay text exceeds limits");
        if (value.Length == 0)
        {
            writer.Write(0);
            return;
        }
        // One write for the fixed-width byte count and the UTF-8 payload.
        Span<byte> bytes = value.Length <= 128
            ? stackalloc byte[sizeof(int) + 384]
            : new byte[sizeof(int) + Encoding.UTF8.GetByteCount(value)];
        int size = Encoding.UTF8.GetBytes(value, bytes[sizeof(int)..]);
        if (writer.BaseStream.Position + sizeof(int) + size > MaximumBytes - HeaderBytes)
            throw new InvalidDataException("Overlay document exceeds limits");
        BinaryPrimitives.WriteInt32LittleEndian(bytes, size);
        writer.Write(bytes[..(sizeof(int) + size)]);
    }

    private static void Number(this BinaryWriter writer, float value)
    {
        if (!float.IsFinite(value) || value < 0 || value > 32768)
            throw new InvalidDataException("Invalid flow geometry");
        writer.Write(value);
    }

    private static void WriteRoutes(BinaryWriter writer, Dictionary<string, string>? sections,
        ImmutableArray<WalkthroughSegment> routes)
    {
        writer.Write(routes.Length);
        foreach (var route in routes)
        {
            writer.Text(route.Key);
            var section = sections!.GetValueOrDefault(route.Section) ?? "路线";
            writer.Text(string.IsNullOrWhiteSpace(route.Condition.Display)
                ? section
                : section + " · " + route.Condition.Display);
            writer.Text(route.From.Requirement is { } requirement
                ? $"{route.From.Label.Display}（需先完成：{requirement}）"
                : route.From.Label.Display);
            writer.Text(route.To.Label.Display);
            writer.Write(route.Steps.Length);
            foreach (var step in route.Steps) WriteStep(writer, step);
        }
    }

    private static void WriteStep(BinaryWriter writer, WalkthroughStep step)
    {
        writer.Text(step.Kind);
        writer.Text(step.Text.Original);
        writer.Text(step.Text.Display);
        writer.Write(step.Text.Machine ? 1 : 0);
        writer.Text(step.SaveKey ?? "");
        writer.Write(step.Achievement ? 1 : 0);
        writer.Write(GuideReadingText.IsHeading(step) ? 1 : 0);
        var alternatives = step.Alternatives.IsDefault ? [] : step.Alternatives;
        if (alternatives.Length > 128)
            throw new InvalidDataException("Too many alternative choices");
        writer.Write(alternatives.Length);
        foreach (var alternative in alternatives)
        {
            writer.Text(alternative.Original);
            writer.Text(alternative.Display);
            writer.Write(alternative.Machine ? 1 : 0);
        }
    }

    private static void WriteFlow(BinaryWriter writer, GuideFlowLayout? flow,
        ImmutableArray<WalkthroughSegment> routes)
    {
        writer.Write(flow is null ? 0 : 1);
        if (flow is null) return;
        if (flow.Nodes.Length > 512 || flow.Edges.Length > 768)
            throw new InvalidDataException("Flow exceeds limits");
        writer.Number(flow.Width);
        writer.Number(flow.Height);
        writer.Write(flow.Truncated ? 1 : 0);
        writer.Write(flow.Nodes.Length);
        foreach (var node in flow.Nodes)
        {
            writer.Text(node.Kind);
            writer.Text(node.Label);
            writer.Text(node.EndingType);
            writer.Number(node.X);
            writer.Number(node.Y);
            writer.Number(node.Width);
            writer.Number(node.Height);
        }
        writer.Write(flow.Edges.Length);
        int points = 0;
        foreach (var edge in flow.Edges)
        {
            if (!ValidEdge(edge, flow.Nodes.Length, routes) || points > 32768 - edge.Points.Length)
                throw new InvalidDataException("Invalid flow reference");
            points += edge.Points.Length;
            writer.Write(edge.From);
            writer.Write(edge.To);
            writer.Write(edge.Route);
            writer.Write(edge.Start);
            writer.Write(edge.Count);
            writer.Write(edge.Choices);
            writer.Write(edge.Section);
            writer.Write(edge.Unlock ? 1 : 0);
            writer.Write(edge.Points.Length);
            foreach (var point in edge.Points)
            {
                writer.Number(point.X);
                writer.Number(point.Y);
            }
            var label = edge.Label ?? edge.Points[0];
            writer.Number(label.X);
            writer.Number(label.Y);
        }
    }

    private static bool ValidEdge(GuideFlowEdge edge, int nodes, ImmutableArray<WalkthroughSegment> routes)
    {
        if (edge.From < 0 || edge.From >= nodes || edge.To < 0 || edge.To >= nodes) return false;
        if (edge.Route < 0 || edge.Route >= routes.Length || edge.Section is < 0 or > 511) return false;
        var steps = routes[edge.Route].Steps.Length;
        if (edge.Start < 0 || edge.Count < 0 || edge.Start > steps - edge.Count) return false;
        if (edge.Choices < 0 || edge.Choices > edge.Count) return false;
        // The curve is a starting point followed by groups of three Bézier points.
        return edge.Points.Length is >= 4 and <= 1024 && (edge.Points.Length - 1) % 3 == 0;
    }

    private static void WriteReading(BinaryWriter writer, MemoryStream output, GuideLocalReading? reading)
    {
        writer.Write(reading is null ? 0 : 1);
        if (reading is null) return;
        if (reading.Channel is < OverlayChannel.Network or > OverlayChannel.Notes || reading.Files.Length > 128 || reading.File < 0 ||
            reading.File > 127 || reading.Page < 0 || reading.Page > 2000 || reading.Pages is < 0 or > 2000)
            throw new InvalidDataException("Invalid reader position");
        writer.Write(reading.Channel);
        writer.Write(reading.HasNetwork ? 1 : 0);
        writer.Write(reading.HasGuides ? 1 : 0);
        writer.Write(reading.HasNotes ? 1 : 0);
        writer.Write(reading.Files.Length);
        foreach (var file in reading.Files) writer.Text(file);
        writer.Write(reading.File);
        writer.Write(reading.Page);
        writer.Write(reading.Pages);
        writer.Text(reading.Notice);
        WritePage(writer, output, reading.Content);
        if (!float.IsFinite(reading.Progress) || reading.Progress is < 0 or > 1 ||
            !float.IsFinite(reading.Zoom) || reading.Zoom is < .6f or > 4)
            throw new InvalidDataException("Invalid reading position");
        writer.Write(reading.Progress);
        writer.Write(reading.Zoom);
    }

    private static void WritePage(BinaryWriter writer, MemoryStream output, ReadingPage? page)
    {
        writer.Text(page?.Label ?? "");
        var blocks = page?.Blocks ?? [];
        if (blocks.Length > 2048) throw new InvalidDataException("Too many reading blocks");
        writer.Write(blocks.Length);
        foreach (var block in blocks)
        {
            writer.Text(block.Kind);
            writer.Text(block.Text);
            var rows = block.Rows.IsDefault ? [] : block.Rows;
            if (rows.Length > 128 || rows.Any(r => r.Length > 128))
                throw new InvalidDataException("Table exceeds limits");
            writer.Write(rows.Length);
            foreach (var row in rows)
            {
                writer.Write(row.Length);
                foreach (var cell in row) writer.Text(cell);
            }
        }

        int width = page?.ImageWidth ?? 0, height = page?.ImageHeight ?? 0;
        var rgba = page?.Rgba ?? [];
        if (width < 0 || height < 0 || width > 4096 || height > 4096 || (long)width * height > 3_000_000 ||
            rgba.Length != (long)width * height * 4)
            throw new InvalidDataException("Invalid page pixels");
        // Include the trailing progress and zoom before allocating a large page bitmap.
        long size = output.Position + 3 * sizeof(int) + rgba.Length + 2 * sizeof(float);
        if (size > MaximumBytes - HeaderBytes)
            throw new InvalidDataException("Overlay document exceeds limits");
        if (size > output.Capacity) output.Capacity = (int)size;
        writer.Write(width);
        writer.Write(height);
        writer.Write(rgba.Length);
        writer.Write(rgba);
    }
}

// Ephemeral, owned by one launch attempt. Never stored in a launch snapshot or a status event.
public delegate IGameGuideLaunchPlan? OpenGameGuide(LaunchSnapshot snapshot);

public interface IGameGuideLaunchPlan
{
    IReadOnlyDictionary<string, string> Environment { get; }

    // Called only for a newly owned, suspended process. Failure must never prevent its resume.
    void Attach(int pid, long creationFileTime);

    void AttachObserved(ProcessIdentity identity) { }

    void FailedBeforeCreation();
}
