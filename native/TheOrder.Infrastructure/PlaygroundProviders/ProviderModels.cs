using System.Globalization;
using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

internal sealed partial class NativePlaygroundProvider
{
    private readonly object catalogGate = new();
    private Dictionary<string, PlaygroundCapabilities> reportedLimits = new(StringComparer.Ordinal);
    private long directoryRequest, publishedDirectory;

    private PlaygroundCapabilities ModelCapabilities(string id)
    {
        if (Kind is PlaygroundProviderKind.Claude or PlaygroundProviderKind.Gemini)
            lock (catalogGate)
                if (reportedLimits.TryGetValue(id, out var capabilities)) return capabilities;
        return PlaygroundModels.Capabilities(Kind, id);
    }

    private void PublishLimits(long sequence, ImmutableArray<PlaygroundModel> complete)
    {
        if (Kind is not (PlaygroundProviderKind.Claude or PlaygroundProviderKind.Gemini)) return;
        var limits = complete.Where(m => m.Capabilities.ContextTokens.HasValue ||
            m.Capabilities.MaximumOutputTokens.HasValue)
            .ToDictionary(m => m.Id, m => m.Capabilities, StringComparer.Ordinal);
        lock (catalogGate)
        {
            // Publish only complete refreshes. A slower, older request can still
            // finish for its caller but cannot replace the newer directory.
            if (sequence <= publishedDirectory) return;
            reportedLimits = limits;
            publishedDirectory = sequence;
        }
    }

    public async Task<ImmutableArray<PlaygroundModel>> ListModelsAsync(string endpoint,
        CancellationToken cancellation, string? accountId = null)
    {
        endpoint = OfficialEndpoint(endpoint);
        long sequence = Interlocked.Increment(ref directoryRequest);
        var result = ImmutableArray.CreateBuilder<PlaygroundModel>();
        var modelIds = new HashSet<string>(StringComparer.Ordinal);
        var pages = new HashSet<string>(StringComparer.Ordinal);
        string? path = Kind switch
        {
            PlaygroundProviderKind.Gemini => "models?pageSize=100",
            PlaygroundProviderKind.Claude => "models?limit=100",
            _ => "models"
        };
        try
        {
            while (path is not null)
            {
                cancellation.ThrowIfCancellationRequested();
                // This is a directory byte/page boundary, not a paid tool-call
                // allowance. Never return a silently truncated partial catalog.
                if (pages.Count >= 100 || !pages.Add(path)) throw Invalid("模型目录分页重复或超过安全容量；未返回不完整列表。");
                using var response = await RequestAsync(endpoint, path, HttpMethod.Get, null,
                    cancellation, accountId).ConfigureAwait(false);
                var json = await ReadJsonAsync(response, cancellation).ConfigureAwait(false);
                path = AppendPage(json, result, modelIds);
            }
            cancellation.ThrowIfCancellationRequested();
            var complete = result.ToImmutable();
            PublishLimits(sequence, complete);
            return complete;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or
            FormatException or IOException)
        {
            throw Invalid("模型目录响应异常或读取中断；未使用旧列表或把失败当作空结果。");
        }
    }

    private string? AppendPage(JsonNode json, ImmutableArray<PlaygroundModel>.Builder result,
        HashSet<string> modelIds)
    {
        string listField = Kind is PlaygroundProviderKind.Gemini or PlaygroundProviderKind.ChatGPT ? "models" : "data";
        if (json is not JsonObject || json[listField] is not JsonArray models)
            throw Invalid("模型目录缺少有效列表；未将接口异常当成空目录。");
        string idField = Kind switch
        {
            PlaygroundProviderKind.Gemini => "name",
            PlaygroundProviderKind.ChatGPT => "slug",
            _ => "id"
        };
        foreach (var item in models)
        {
            if (item is not JsonObject) throw Invalid("模型目录条目格式异常。");
            if (Kind == PlaygroundProviderKind.ChatGPT && ReadString(item["visibility"]) != "list") continue;
            string id;
            try
            {
                id = CleanModel(ReadString(item[idField]));
            }
            catch (PlaygroundProviderException)
            {
                throw Invalid("模型目录包含无效编号；未将格式异常当作空目录。");
            }
            if (!modelIds.Add(id)) continue;
            if (result.Count >= 10000) throw Invalid("模型目录超过安全容量；未返回不完整列表。");
            result.Add(ReadModel(id, item));
        }
        return NextPage(json, models.Count);
    }

    private string? NextPage(JsonNode json, int received)
    {
        if (Kind == PlaygroundProviderKind.Gemini)
        {
            string? token = ModelString(json["nextPageToken"], 1000);
            return string.IsNullOrEmpty(token) ? null : "models?pageSize=100&pageToken=" + Uri.EscapeDataString(token);
        }
        if (Kind == PlaygroundProviderKind.Claude)
        {
            if (json["has_more"] is not JsonValue flag || !flag.TryGetValue<bool>(out bool more))
                throw Invalid("Claude 模型目录缺少有效分页终态；未返回不完整列表。");
            if (!more) return null;
            string? cursor = ModelString(json["last_id"], 1000);
            if (string.IsNullOrEmpty(cursor) || received == 0)
                throw Invalid("Claude 模型目录缺少下一页游标；未返回不完整列表。");
            return "models?limit=100&after_id=" + Uri.EscapeDataString(cursor);
        }
        // These endpoints return one complete list. Never silently drop a page.
        if (ReadBoolean(json["has_more"]) || !string.IsNullOrEmpty(ReadString(json["nextPageToken"])) ||
            !string.IsNullOrEmpty(ReadString(json["next_page"])))
            throw Invalid("模型目录返回了未支持的分页方式；未将部分目录当成完整结果。");
        return null;
    }

    private PlaygroundModel ReadModel(string id, JsonNode item)
    {
        var methods = ModelMethods(item, out bool methodsReported);
        string name = Kind switch
        {
            PlaygroundProviderKind.Gemini => ReadString(item["displayName"], ReadString(item["display_name"], id)),
            PlaygroundProviderKind.DeepSeek => ReadString(item["name"], ReadString(item["display_name"], id)),
            _ => ReadString(item["display_name"], id)
        };
        var capabilities = PlaygroundModels.Capabilities(Kind, id);
        var (input, output) = Kind switch
        {
            PlaygroundProviderKind.Claude => (item["max_input_tokens"], item["max_tokens"]),
            PlaygroundProviderKind.Gemini => (item["inputTokenLimit"] ?? item["input_token_limit"],
                item["outputTokenLimit"] ?? item["output_token_limit"]),
            _ => (null, null)
        };
        capabilities = capabilities with
        {
            ContextTokens = ReadInteger(input) is > 0 and var context ? context : null,
            MaximumOutputTokens = ReadCount(output) is > 0 and var maximum ? maximum : null
        };
        return new(id, MediaFields.Prefix(name, 240), capabilities)
        {
            Version = ModelString(item["version"], 128),
            CreatedAt = ModelCreatedAt(item),
            GenerationMethods = methods,
            GenerationMethodsReported = methodsReported,
            Lifecycle = ModelString(item["lifecycle"], 64),
            CatalogFamily = Kind == PlaygroundProviderKind.Claude ? ModelString(item["line"], 64) : null,
            CatalogTextOutput = ModelTextOutput(item["output_modalities"] ?? item["outputModalities"])
        };
    }

    private static string? ModelString(JsonNode? value, int maximum)
    {
        if (value is null) return null;
        if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out string? text)
            || text is null || text.Length > maximum || text.Any(char.IsControl))
            throw Invalid("模型目录元数据格式异常。");
        return text;
    }

    private static readonly string[] GenerationMethodFields =
        ["supportedGenerationMethods", "supported_generation_methods", "supported_actions", "supportedActions"];

    private static ImmutableArray<string> ModelMethods(JsonNode item, out bool reported)
    {
        ImmutableArray<string>.Builder? result = null;
        HashSet<string>? seen = null;
        foreach (string field in GenerationMethodFields)
        {
            if (item[field] is null) continue;
            result ??= ImmutableArray.CreateBuilder<string>();
            seen ??= new(StringComparer.Ordinal);
            if (item[field] is not JsonArray values || values.Count > 64)
                throw Invalid("模型生成方法元数据格式异常。");
            foreach (var value in values)
            {
                string method = ModelString(value, 128) ?? throw Invalid("模型生成方法为空。");
                if (seen.Add(method)) result.Add(method);
            }
        }
        reported = result is not null;
        return result?.ToImmutable() ?? [];
    }

    private static bool? ModelTextOutput(JsonNode? value)
    {
        if (value is null) return null;
        if (value is not JsonArray modalities || modalities.Count > 64)
            throw Invalid("模型输出类型格式异常。");
        bool text = false;
        // Continue validating metadata after finding text.
        foreach (var modality in modalities)
        {
            string name = ModelString(modality, 64) ?? throw Invalid("模型输出类型为空。");
            text |= name.Equals("text", StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }

    private static DateTimeOffset? ModelCreatedAt(JsonNode item)
    {
        var value = item["created_at"] ?? item["created"];
        if (value is null) return null;
        if (value is JsonValue scalar && scalar.TryGetValue<string>(out string? text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
            return date;
        if (ReadInteger(value) is { } unix && unix <= 253402300799)
            return DateTimeOffset.FromUnixTimeSeconds(unix);
        throw Invalid("模型创建时间元数据格式异常。");
    }
}
