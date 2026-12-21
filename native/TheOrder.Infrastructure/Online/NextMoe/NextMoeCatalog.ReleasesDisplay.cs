using TheOrder.Domain;
using static TheOrder.Infrastructure.Online.NextMoeJson;
using static TheOrder.Infrastructure.Online.CatalogJson;

namespace TheOrder.Infrastructure.Online;

public sealed partial class NextMoeCatalog
{
    public Task<CatalogReleasesPage> LoadReleasesAsync(string workId, string? cursor, bool refresh,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!CatalogIds.IsNextMoe(workId) || !NextMoeProtocol.StrictCursor(cursor))
            throw new OnlineException(OnlineFailure.InvalidRequest);
        return editions.LoadAsync(new(workId, cursor ?? ""), refresh, async scope =>
        {
            var parameters = Parameters();
            parameters["limit"] = "100";
            if (cursor is not null) parameters["cursor"] = cursor;
            using var body = await transport.GetAsync("catalog/works/" + workId + "/releases",
                parameters, scope).ConfigureAwait(false);
            RequireList(body.RootElement, 100);
            var cursorField = Field(body.RootElement, "next_cursor");
            string? next = cursorField.ValueKind == JsonValueKind.Undefined ? null
                : cursorField.ValueKind == JsonValueKind.String
                    ? cursorField.GetString()
                    : throw new OnlineException(OnlineFailure.InvalidResponse);
            if (!NextMoeProtocol.StrictCursor(next) || next is not null && next == cursor)
                throw new OnlineException(OnlineFailure.InvalidResponse);
            var rows = Rows(body.RootElement, "items").Select(row => MapDisplayRelease(row, workId)).ToImmutableArray();
            if (rows.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != rows.Length)
                throw new OnlineException(OnlineFailure.InvalidResponse);
            return (new CatalogReleasesPage(workId, rows, next, Now), body.Bytes);
        }, cancellation);
    }

    private static CatalogReleaseEdition MapDisplayRelease(JsonElement row, string workId)
    {
        string Required(string name, int maximum)
        {
            var field = Field(row, name);
            if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } value ||
                value.Length > maximum || value != value.Trim())
                throw new OnlineException(OnlineFailure.InvalidResponse);
            return value;
        }
        string? Optional(string name, int maximum)
        {
            var field = Field(row, name);
            if (field.ValueKind == JsonValueKind.Null) return null;
            if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } value || value.Length > maximum)
                throw new OnlineException(OnlineFailure.InvalidResponse);
            return value;
        }
        var parent = Field(row, "work_id");
        if (Text(row, "object") != "release" || parent.ValueKind != JsonValueKind.Null &&
            (parent.ValueKind != JsonValueKind.String || parent.GetString() != workId))
            throw new OnlineException(OnlineFailure.InvalidResponse);
        var language = Required("lang", 32);
        var platform = Required("platform", 64);
        var platformRows = Field(row, "platforms");
        var references = Field(row, "refs");
        if (platformRows.ValueKind != JsonValueKind.Array || platformRows.GetArrayLength() > 32
            || references.ValueKind != JsonValueKind.Array || references.GetArrayLength() > 128)
            throw new OnlineException(OnlineFailure.InvalidResponse);
        var platforms = platformRows.EnumerateArray().Select(value =>
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 64 } text ||
                text != text.Trim())
                throw new OnlineException(OnlineFailure.InvalidResponse);
            return text;
        }).ToList();
        // Some live rows provide only platform. Do not lose that explicit value or infer others.
        if (platform.Length > 0 && !platforms.Contains(platform, StringComparer.Ordinal))
            platforms.Add(platform);
        var refs = references.EnumerateArray().Select(reference =>
        {
            var source = Field(reference, "source");
            var external = Field(reference, "external_id");
            if (source.ValueKind != JsonValueKind.String || external.ValueKind != JsonValueKind.String)
                throw new OnlineException(OnlineFailure.InvalidResponse);
            var s = source.GetString()!;
            var id = external.GetString()!;
            return new WorkReference(s, id, ReleaseReferenceUrl(s, id));
        }).ToImmutableArray();
        CatalogReleaseEngine? engine = null;
        var engineField = Field(row, "engine");
        if (engineField.ValueKind is not JsonValueKind.Undefined and not JsonValueKind.Null)
        {
            if (engineField.ValueKind != JsonValueKind.Object || Text(engineField, "object") != "engine"
                || Field(engineField, "id").ValueKind != JsonValueKind.String
                || Field(engineField, "display_name").ValueKind != JsonValueKind.String)
                throw new OnlineException(OnlineFailure.InvalidResponse);
            engine = new(Field(engineField, "id").GetString()!, Field(engineField, "display_name").GetString()!);
        }
        var result = new CatalogReleaseEdition(Required("id", 20), workId, Optional("title", 512), null,
            Required("release_kind", 64), Optional("date", 10), language.Length == 0 ? [] : [language],
            platforms.Distinct(StringComparer.Ordinal).ToImmutableArray(), refs)
        { Engine = engine };
        if (!CatalogReleaseFacts.Valid(result, workId))
            throw new OnlineException(OnlineFailure.InvalidResponse);
        return result;
    }

    private static string? ReleaseReferenceUrl(string source, string id)
    {
        if (source == "getchu" && CatalogIds.IsNextMoe(id))
            return "https://www.getchu.com/soft.phtml?id=" + id;
        return ReferenceUrl(source, id);
    }
}
