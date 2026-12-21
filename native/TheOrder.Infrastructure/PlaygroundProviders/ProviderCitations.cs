using System.Buffers;
using System.Text;
using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

// References reported by search or during streaming may have no range.
// Final annotations for the same URL take precedence, even if the reported
// range cannot safely be displayed in a UTF-16 editor.
internal sealed class ProviderCitations(PlaygroundProviderKind kind)
{
    private readonly record struct Citation(JsonObject Data, int? Offset, int? Start, int? End);

    private readonly List<Citation> entries = [];
    private HashSet<string>? ambiguous;

    public void Add(JsonObject value) => entries.Add(new(value.DeepClone().AsObject(), null, null, null));

    public void MarkAmbiguous(JsonObject annotation)
    {
        ambiguous ??= new(StringComparer.Ordinal);
        ambiguous.Add(annotation.ToJsonString());
    }

    public void AddPart(JsonObject part, string text, int offset)
    {
        if (part["annotations"] is JsonArray annotations)
        {
            var positions = kind == PlaygroundProviderKind.Gemini ? Utf16Positions(text, annotations) : null;
            foreach (var value in annotations.OfType<JsonObject>())
            {
                int? start = ReadCount(value["start_index"]), end = ReadCount(value["end_index"]);
                if (positions is not null)
                {
                    if (ReadString(value["type"]) != "url_citation") continue;
                    if (start is int a && end is int b && positions.TryGetValue(a, out int left)
                        && positions.TryGetValue(b, out int right) && ambiguous?.Contains(value.ToJsonString()) != true)
                    {
                        start = left;
                        end = right;
                    }
                    else start = end = null;
                }
                // Only the public range changes. Replay still needs the native
                // byte offsets and signatures on the original JSON.
                entries.Add(new(value, offset, start, end));
            }
        }
        if (part["citations"] is JsonArray clauses)
            foreach (var value in clauses.OfType<JsonObject>()) Add(value);
    }

    // Gemini indexes bytes. Visit only the requested boundaries, in order, so
    // even overlapping and out-of-order citations share a single pass over text.
    private static Dictionary<int, int> Utf16Positions(string text, JsonArray annotations)
    {
        var requested = new SortedSet<int>();
        foreach (var value in annotations.OfType<JsonObject>())
        {
            if (ReadString(value["type"]) != "url_citation") continue;
            if (ReadCount(value["start_index"]) is not int start
                || ReadCount(value["end_index"]) is not int end || end <= start) continue;
            requested.Add(start);
            requested.Add(end);
        }

        var positions = new Dictionary<int, int>(requested.Count);
        int bytes = 0, characters = 0;
        foreach (int target in requested)
        {
            while (bytes < target)
            {
                if (Rune.DecodeFromUtf16(text.AsSpan(characters), out Rune rune, out int consumed) != OperationStatus.Done)
                    return positions;
                bytes += rune.Utf8SequenceLength;
                characters += consumed;
            }
            // A byte inside a multi-byte character is never a valid boundary.
            if (bytes == target) positions.Add(target, characters);
        }
        return positions;
    }

    public ImmutableArray<PlaygroundSource> Build(StringBuilder text)
    {
        if (entries.Count == 0) return [];
        var rangedUrls = entries.Where(c => c.Offset.HasValue).Select(c => ReadString(c.Data["url"]))
            .ToHashSet(StringComparer.Ordinal);
        bool? surrogateFree = null;
        var sources = ImmutableArray.CreateBuilder<PlaygroundSource>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (citation, offset, first, last) in entries)
        {
            string url = ReadString(citation["url"]);
            if (!SafePublicUrl(url, out string normalized)) continue;
            if (offset is null && rangedUrls.Contains(url)) continue;

            bool exact = offset is not null && first is not null && last is not null && last > first
                && (long)last.Value + offset.Value <= text.Length
                && (kind == PlaygroundProviderKind.Gemini || (surrogateFree ??= !text.ToString().Any(char.IsSurrogate)));
            int? start = exact ? first + offset : null;
            int? end = exact ? last + offset : null;
            string fingerprint = normalized + "|" + start + "|" + end;
            if (!seen.Add(fingerprint)) continue;
            string id = "web-" + Sha256Hex.Utf8(fingerprint)[..20].ToLowerInvariant();
            sources.Add(new(id, PlaygroundSourceKind.Web, ReadString(citation["title"], new Uri(normalized).Host))
            {
                Url = normalized,
                Quote = ReadString(citation["cited_text"]) is { Length: > 0 } quote
                    ? MediaFields.Prefix(quote, 2000)
                    : null,
                Start = start,
                End = end,
                HasExactRange = exact,
                Retention = kind == PlaygroundProviderKind.Gemini
                    ? PlaygroundRetention.SessionOnly
                    : PlaygroundRetention.Portable
            });
            if (sources.Count >= 64) break;
        }
        return sources.ToImmutable();
    }
}
