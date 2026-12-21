using System.Collections.Immutable;
using System.Text.Json;
using Jint;

namespace TheOrder.Presentation;

public sealed class GuideDagreLayout : IGuideFlowLayout
{
    private static readonly Lazy<string> Dagre = Script("dagre"), Routing = Script("routing");

    private static Lazy<string> Script(string name) => new(() =>
    {
        using var stream = typeof(GuideDagreLayout).Assembly.GetManifestResourceStream($"TheOrder.GuideFlow.{name}.js")
            ?? throw new InvalidOperationException();
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    // Outside the browser there is no font host. Approximate only the measured width.
    private static float Width(WalkthroughFlowNode n)
    {
        var weight = n.Weight;
        var size = n.Label.EnumerateRunes().Sum(r => weight == 0
            ? (r.Value >= 0x2e80 ? 10.5f : 6f) : (r.Value >= 0x2e80 ? 13f : 7f));
        if (n.Kind == "save") return Math.Clamp((size + 16) / .66f, 104, 360);
        return weight == 0 ? Math.Clamp(size + 22, 76, 160) : Math.Clamp(size + 30, weight == 3 ? 116 : 90, 230);
    }

    public Task<GuideFlowLayout?> CreateAsync(WalkthroughDocument document, CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            var model = WalkthroughFlowGraph.Build(document);
            if (model.Nodes.IsEmpty) return null;
            var input = new
            {
                nodes = model.Nodes.Select(n => new
                {
                    id = n.Id,
                    kind = n.Kind,
                    label = n.Label,
                    endingType = n.EndingType,
                    weight = n.Weight,
                    width = Width(n),
                    height = n.Height
                }),
                edges = model.Edges.Select(e => new { id = e.Id, from = e.From, to = e.To, choices = e.Choices })
            };
            using var engine = new Engine(options => options.Strict().LimitMemory(64_000_000).MaxStatements(5_000_000)
                .TimeoutInterval(TimeSpan.FromSeconds(2)).LimitRecursion(256).CancellationToken(cancellation));
            // No CLR/module/IO bindings. API strings enter as JSON data, never code.
            // Dagre clones its JSON-only layout options. Jint has no browser
            // structuredClone host API; these options contain no transferable types.
            engine.Execute("function structuredClone(value){return JSON.parse(JSON.stringify(value));}");
            engine.Execute(Dagre.Value);
            engine.Execute(Routing.Value);
            engine.SetValue("guideInput", JsonSerializer.Serialize(input));
            string result = engine.Evaluate(
                "const { nodes, edges } = JSON.parse(guideInput); JSON.stringify(guideLayout(nodes, edges));").AsString();
            if (result.Length > 2_000_000) throw new InvalidDataException();
            using var json = JsonDocument.Parse(result);
            var root = json.RootElement;
            float Number(JsonElement value)
            {
                float n = value.GetSingle();
                if (!float.IsFinite(n) || n < 0 || n > 32768) throw new InvalidDataException();
                return n;
            }
            var geometry = root.GetProperty("nodes").EnumerateArray().ToArray();
            var nodes = model.Nodes.Select((n, i) => new GuideFlowNode(n.Kind, n.Label,
                        Number(geometry[i].GetProperty("x")), Number(geometry[i].GetProperty("y")),
                Number(geometry[i].GetProperty("width")), Number(geometry[i].GetProperty("height")), n.EndingType ?? ""))
                .ToImmutableArray();
            var ids = model.Nodes.Select((n, i) => (n.Id, i)).ToDictionary(x => x.Id, x => x.i);
            var sections = document.Sections.Select((s, i) => (s.Key, i)).ToDictionary(x => x.Key, x => x.i);
            var lines = root.GetProperty("edges").EnumerateArray().ToArray();
            int points = 0;
            var edges = model.Edges.Select((e, i) =>
            {
                var line = lines[i].GetProperty("points").EnumerateArray().Select(p =>
                    new GuideFlowPoint(Number(p.GetProperty("x")), Number(p.GetProperty("y")))).ToImmutableArray();
                points += line.Length;
                if (line.Length is < 2 or > 1024 || points > 32768) throw new InvalidDataException();
                var label = lines[i].GetProperty("label");
                return new GuideFlowEdge(ids[e.From], ids[e.To], e.RouteIndex, e.Start, e.Count, e.Choices,
                    sections.GetValueOrDefault(e.Section), e.Kind == "unlock", line,
                    new(Number(label.GetProperty("x")), Number(label.GetProperty("y"))));
            }).ToImmutableArray();
            return new GuideFlowLayout(Number(root.GetProperty("width")), Number(root.GetProperty("height")),
                nodes, edges, model.Truncated);
        }, cancellation);
}
