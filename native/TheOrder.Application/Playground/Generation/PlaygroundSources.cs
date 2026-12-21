using static TheOrder.Application.Playground.PlaygroundText;

namespace TheOrder.Application.Playground;

internal static class PlaygroundSources
{
    internal static ImmutableArray<PlaygroundSource> FinalSources(PlaygroundTurn turn, string text)
    {
        return turn.Sources.Values.Take(64).Select(source =>
        {
            int marker = text.IndexOf("[[" + source.Id + "]]", StringComparison.Ordinal);
            bool range = source.HasExactRange && source.Start is >= 0 && source.End > source.Start &&
                source.End <= text.Length;
            if (marker >= 0)
                return source with { Start = marker, End = marker + source.Id.Length + 4, HasExactRange = true };
            return range ? source : source with { Start = null, End = null, HasExactRange = false };
        }).ToImmutableArray();
    }

    internal static string CheckCitations(PlaygroundTurn turn)
    {
        string text = turn.Text.ToString();
        string originalText = text;
        text = CitationMarker.Replace(text, match => turn.Sources.ContainsKey(match.Groups[1].Value)
            ? match.Value
            : "[未核验引用]");
        if (text != originalText)
            foreach (var source in turn.Sources.Values.ToArray())
                turn.Sources[source.Id] = source with { HasExactRange = false };
        return text;
    }

    internal static void RegisterPriorWebSources(PlaygroundTurn turn, PlaygroundMessage message)
    {
        foreach (var source in message.Sources.Where(s => s.Kind == PlaygroundSourceKind.Web &&
            s.Retention == PlaygroundRetention.Portable))
            turn.RegisterWeb(source with { Start = null, End = null, HasExactRange = false });
    }

    internal static void RegisterAdmittedWebSources(PlaygroundTurn turn)
    {
        var snapshot = turn.Snapshot;
        var admission = turn.AdmissionFor(snapshot);
        foreach (var message in snapshot.Messages.Where(m => turn.ContextMessageIds.Contains(m.Id) &&
            m.Retention == PlaygroundRetention.Portable))
            if (admission.Allows(message)) RegisterPriorWebSources(turn, message);
    }
}
