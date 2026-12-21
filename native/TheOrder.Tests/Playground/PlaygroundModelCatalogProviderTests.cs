using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using TheOrder.Infrastructure.PlaygroundProviders;
using Xunit;

namespace TheOrder.Tests;

public sealed class PlaygroundModelCatalogProviderTests
{
    [Theory]
    [InlineData(PlaygroundProviderKind.Claude)]
    [InlineData(PlaygroundProviderKind.Gemini)]
    public async Task CompleteDirectoryBudgetsFollowTheSelectedModelAndSurviveAnIncompleteRefresh(
        PlaygroundProviderKind kind)
    {
        bool google = kind == PlaygroundProviderKind.Gemini;
        JsonObject Model(string id, int input, int output) => google
            ? new() { ["name"] = "models/" + id, ["inputTokenLimit"] = input, ["outputTokenLimit"] = output }
            : new() { ["id"] = id, ["max_input_tokens"] = input, ["max_tokens"] = output };
        var models = new JsonArray(Model("small", 16000, 2048), Model("large", 200000, 32000));
        var complete = google ? new JsonObject { ["models"] = models } : new()
        {
            ["data"] = models,
            ["has_more"] = false
        };
        var partial = google ? new JsonObject
        {
            ["models"] = new JsonArray(Model("small", 200, 40)),
            ["nextPageToken"] = "next"
        }
            : new() { ["data"] = new JsonArray(Model("small", 200, 40)), ["has_more"] = true, ["last_id"] = "small" };
        var answer = JsonNode.Parse(google
            ? """{"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"OK"}]}]}"""
            : """{"stop_reason":"end_turn","content":[{"type":"text","text":"OK"}]}""")!.AsObject();
        using var fixture = new Fixture(kind, Json(complete), Json(partial), Json(new()), Json(answer), Json(answer));
        var provider = fixture.Provider;
        var list = await provider.ListModelsAsync(provider.DefaultEndpoint, default);
        Assert.Equal(16000L, list[0].Capabilities.ContextTokens);
        Assert.Equal(200000L, list[1].Capabilities.ContextTokens);
        await Assert.ThrowsAsync<PlaygroundProviderException>(() =>
            provider.ListModelsAsync(provider.DefaultEndpoint, default));
        foreach (var (id, expected) in new[] { ("small", 2048), ("large", 12000) })
        {
            var request = new PlaygroundProviderRequest(Guid.NewGuid(), Guid.NewGuid(), kind,
                provider.DefaultEndpoint, id, "", [new("user", "hello")])
            { Binding = "fixture", MaximumOutputTokens = 12000 };
            var events = new List<PlaygroundProviderEvent>();
            await foreach (var item in provider.SendAsync(request, default)) events.Add(item);
            Assert.Contains(events, e => e.Kind == PlaygroundProviderEventKind.Completed);
            var body = JsonNode.Parse(fixture.Handler.Requests[^1].Body!)!;
            Assert.Equal(expected, (google
                ? body["generation_config"]!["max_output_tokens"]
                : body["max_tokens"])!.GetValue<int>());
        }
        Assert.Null(provider.Capabilities("unlisted", provider.DefaultEndpoint).ContextTokens);
    }

    [Fact]
    public async Task GoogleReadsBeyondFivePagesAndPreservesCamelAndSnakeGenerationMetadata()
    {
        var pages = Enumerable.Range(0, 6).Select(index => new JsonObject
        {
            ["models"] = new JsonArray(new JsonObject
            {
                ["name"] = "models/gemini-3." + index + "-flash",
                ["displayName"] = "Catalog fixture",
                ["version"] = "001",
                [index % 2 == 0 ? "supportedGenerationMethods" : "supported_actions"] = new JsonArray("generateContent")
            }),
            ["nextPageToken"] = index < 5 ? "next+" + index : null
        }).Select(Json).ToArray();
        using var fixture = new Fixture(PlaygroundProviderKind.Gemini, pages);
        var result = await fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default);
        Assert.Equal(6, result.Length);
        Assert.Equal(6, fixture.Handler.Requests.Count);
        Assert.All(result, model =>
        {
            Assert.True(model.GenerationMethodsReported);
            Assert.Equal("generateContent", Assert.Single(model.GenerationMethods));
            Assert.Equal("001", model.Version);
        });
        Assert.Equal("?pageSize=100&pageToken=next%2B0", fixture.Handler.Requests[1].Uri.Query);
        Assert.Equal("gemini-3.5-flash",
            Assert.Single(PlaygroundModelSelection.SelectLatest(PlaygroundProviderKind.Gemini, result)).Id);
        Assert.All(fixture.Handler.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Body);
        });
    }

    [Fact]
    public async Task GoogleRefreshIncludesHydrogenAndCarbonFromNewCatalogPages()
    {
        using var fixture = new Fixture(PlaygroundProviderKind.Gemini,
            Json(JsonNode.Parse("""{"models":[{"name":"models/gemini-3.8-flash"}]}""")!.AsObject()),
            Json(JsonNode
                .Parse(
                    """{"models":[{"name":"models/gemini-3.8-flash"},{"name":"models/gemini-4-hydrogen","displayName":"Gemini 4 Hydrogen","supportedGenerationMethods":["generateContent"]}],"nextPageToken":"carbon"}""")!.AsObject()),
            Json(JsonNode
                .Parse(
                    """{"models":[{"name":"models/gemini-4-carbon","displayName":"Gemini 4 Carbon","supported_actions":["interactions.create"]}]}""")!.AsObject()));
        var first = await fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default);
        Assert.Equal("gemini-3.8-flash",
            Assert.Single(PlaygroundModelSelection.SelectLatest(PlaygroundProviderKind.Gemini, first)).Id);

        var refreshed = await fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default);
        var chosen = PlaygroundModelSelection.SelectLatest(PlaygroundProviderKind.Gemini, refreshed);
        Assert.Equal(new[] { "gemini-4-hydrogen", "gemini-4-carbon" }, chosen.Select(model => model.Id));
        Assert.All(chosen, model =>
        {
            Assert.True(model.Capabilities.Verified && model.Capabilities.ImageInput && model.Capabilities.Search);
            Assert.StartsWith("Gemini 4 ", model.Name);
        });
        Assert.Contains("xhigh", chosen[0].Capabilities.ReasoningEfforts);
        Assert.DoesNotContain("xhigh", chosen[1].Capabilities.ReasoningEfforts);
        Assert.Equal("?pageSize=100&pageToken=carbon", fixture.Handler.Requests[2].Uri.Query);
    }

    [Fact]
    public async Task OpenAiRefreshUsesOnlyPublicDirectoryMetadataForAnUnfamiliarFamily()
    {
        using var fixture = new Fixture(PlaygroundProviderKind.OpenAI,
            Json(JsonNode.Parse("""{"data":[{"id":"gpt-6.1-sol","created":1790000000}]}""")!.AsObject()),
            Json(JsonNode
                .Parse(
                    """{"data":[{"id":"gpt-6.1-sol","created":1790000000},{"id":"gpt-6-bel","created":1790010000},{"id":"gpt-6.1-bel","created":1790020000},{"id":"gpt-6.1-bel-2026-11-14","created":1790030000},{"id":"gpt-6.1-bel-audio","created":1790040000}]}""")!.AsObject()));
        var first = await fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default);
        Assert.Equal("gpt-6.1-sol",
            Assert.Single(PlaygroundModelSelection.SelectLatest(PlaygroundProviderKind.OpenAI, first)).Id);
        var refreshed = await fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default);
        var chosen = PlaygroundModelSelection.SelectLatest(PlaygroundProviderKind.OpenAI, refreshed);
        Assert.Equal(new[] { "gpt-6.1-sol", "gpt-6.1-bel" }, chosen.Select(model => model.Id));
        Assert.False(chosen[1].Capabilities.Verified);
        Assert.All(fixture.Handler.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Body);
        });
        Assert.Equal(2, fixture.Handler.Requests.Count);
    }

    [Fact]
    public async Task DeepSeekDirectoryUsesOfficialNamesAndRejectsDeclaredNonTextOutput()
    {
        using var fixture = new Fixture(PlaygroundProviderKind.DeepSeek,
            Json(JsonNode
                .Parse(
                    """{"data":[{"id":"deepseek-v5-new-line","name":"DeepSeek V5 New Line","output_modalities":["text"]},{"id":"deepseek-v9-new-line","output_modalities":["image"]}]}""")!.AsObject()));
        var result = await fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default);
        Assert.True(result[0].CatalogTextOutput);
        Assert.False(result[1].CatalogTextOutput);
        var chosen = Assert.Single(PlaygroundModelSelection.SelectLatest(PlaygroundProviderKind.DeepSeek, result));
        Assert.Equal("DeepSeek V5 New Line", chosen.Name);
    }

    [Fact]
    public async Task ClaudeUsesAfterIdHasMoreAndCreationMetadataAcrossPages()
    {
        using var fixture = new Fixture(PlaygroundProviderKind.Claude,
            Json(JsonNode
                .Parse(
                    """{"data":[{"id":"claude-opus-5-5","display_name":"Claude fixture","created_at":"2026-09-21T00:00:00Z","lifecycle":"active","line":"opus"}],"has_more":true,"last_id":"claude-opus-5-5"}""")!.AsObject()),
            Json(JsonNode
                .Parse(
                    """{"data":[{"id":"claude-sonnet-4-6","created_at":"2026-08-01T00:00:00Z"}],"has_more":false,"last_id":"claude-sonnet-4-6"}""")!.AsObject()));
        var result = await fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default);
        Assert.Equal(2, result.Length);
        Assert.Equal("?limit=100&after_id=claude-opus-5-5", fixture.Handler.Requests[1].Uri.Query);
        Assert.Equal(DateTimeOffset.Parse("2026-09-21T00:00:00Z"), result[0].CreatedAt);
        Assert.Equal("active", result[0].Lifecycle);
        Assert.Equal("opus", result[0].CatalogFamily);
        Assert.All(fixture.Handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task RepeatedPageCursorFailsRatherThanReturningTheFirstPartialCatalog()
    {
        const string page = """{"models":[{"name":"models/gemini-3.8-flash"}],"nextPageToken":"same"}""";
        using var fixture = new Fixture(PlaygroundProviderKind.Gemini, Json(JsonNode.Parse(page)!.AsObject()),
            Json(JsonNode.Parse(page)!.AsObject()));
        var error = await Assert.ThrowsAsync<PlaygroundProviderException>(() =>
            fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default));
        Assert.Equal(PlaygroundFailureKind.InvalidResponse, error.Failure.Kind);
        Assert.Equal(2, fixture.Handler.Requests.Count);
    }

    [Fact]
    public async Task LaterPageHttpFailureDoesNotBecomeAnEmptyOrStaleSuccessfulCatalog()
    {
        using var fixture = new Fixture(PlaygroundProviderKind.Gemini,
            Json(JsonNode.Parse("""{"models":[{"name":"models/gemini-4-argon"}],"nextPageToken":"next"}""")!
                .AsObject()),
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
        var error = await Assert.ThrowsAsync<PlaygroundProviderException>(() =>
            fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default));
        Assert.Equal(503, error.Failure.HttpStatus);
        Assert.Equal(2, fixture.Handler.Requests.Count);
    }

    [Theory]
    [InlineData("""{"data":[{"id":"claude-opus-5-5"}],"has_more":true}""")]
    [InlineData("""{"data":[],"has_more":true,"last_id":"missing"}""")]
    [InlineData("""{"data":[{"id":"claude-opus-5-5"}],"has_more":"yes"}""")]
    public async Task ClaudeRejectsIncompleteOrMalformedPagination(string body)
    {
        using var fixture = new Fixture(PlaygroundProviderKind.Claude, Json(JsonNode.Parse(body)!.AsObject()));
        var error = await Assert.ThrowsAsync<PlaygroundProviderException>(() =>
            fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default));
        Assert.Equal(PlaygroundFailureKind.InvalidResponse, error.Failure.Kind);
        Assert.Single(fixture.Handler.Requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":"invalid"}""")]
    [InlineData("""{"data":[{"id":"gpt-6.1-sol","created":-1}]}""")]
    public async Task InvalidCatalogDoesNotMasqueradeAsARealEmptyList(string body)
    {
        using var fixture = new Fixture(PlaygroundProviderKind.OpenAI, Json(JsonNode.Parse(body)!.AsObject()));
        await Assert.ThrowsAsync<PlaygroundProviderException>(() =>
            fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default));
        Assert.Single(fixture.Handler.Requests);
    }

    [Fact]
    public async Task GenuineEmptyAndVisibleUnknownModelsRemainDistinctFromFailedOrInventedLists()
    {
        using var fixture = new Fixture(PlaygroundProviderKind.OpenAI,
            Json(JsonNode.Parse("""{"data":[]}""")!.AsObject()),
            Json(JsonNode
                .Parse(
                    """{"data":[{"id":"gpt-99-sol","created":1790000000},{"id":"gpt-99-sol","created":1790000000}]}""")!
                        .AsObject()));
        Assert.Empty(await fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default));
        var result = await fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default);
        var model = Assert.Single(result);
        Assert.False(model.Capabilities.Verified);
        Assert.NotNull(model.CreatedAt);
        Assert.Equal("gpt-99-sol",
            Assert.Single(PlaygroundModelSelection.SelectLatest(PlaygroundProviderKind.OpenAI, result)).Id);
    }

    [Fact]
    public async Task GoogleCombinesBothMetadataFormsAndExplicitNonTextActionsStayExcluded()
    {
        using var fixture = new Fixture(PlaygroundProviderKind.Gemini,
            Json(JsonNode
                .Parse(
                    """{"models":[{"name":"models/gemini-4-argon","supportedGenerationMethods":["countTokens"],"supported_actions":["generateContent"]},{"name":"models/gemini-99-flash","supported_actions":["embedContent"]}]}""")!.AsObject()));
        var result = await fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, default);
        Assert.Equal(2, result.Length);
        Assert.Equal(2, result[0].GenerationMethods.Length);
        Assert.Equal("gemini-4-argon",
            Assert.Single(PlaygroundModelSelection.SelectLatest(PlaygroundProviderKind.Gemini, result)).Id);
    }

    [Fact]
    public async Task LateDirectoryResultCannotReplaceNewerLimits()
    {
        static HttpResponseMessage Page(int limit) => Json(new JsonObject
        {
            ["models"] = new JsonArray(new JsonObject { ["name"] = "models/demo", ["outputTokenLimit"] = limit })
        });
        using var fixture = new Fixture(PlaygroundProviderKind.Gemini, Page(6400), Page(1200));
        var provider = fixture.Provider;
        string endpoint = provider.DefaultEndpoint;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Handler.AfterResponse = () =>
        {
            fixture.Handler.AfterResponse = null;
            first.SetResult();
            return release.Task;
        };
        var slow = provider.ListModelsAsync(endpoint, default);
        try
        {
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var latest = await provider.ListModelsAsync(endpoint, default);
            Assert.Equal(1200, Assert.Single(latest).Capabilities.MaximumOutputTokens);
        }
        finally
        {
            release.SetResult();
        }
        Assert.Equal(6400, Assert.Single(await slow).Capabilities.MaximumOutputTokens);
        Assert.Equal(1200, provider.Capabilities("demo", endpoint).MaximumOutputTokens);
    }

    [Fact]
    public async Task DirectoryCancellationDoesNotReturnItsAlreadyReceivedPartialPage()
    {
        using var cancellation = new CancellationTokenSource();
        using var fixture = new Fixture(PlaygroundProviderKind.Gemini,
            Json(JsonNode.Parse("""{"models":[{"name":"models/gemini-4-argon"}],"nextPageToken":"next"}""")!
                .AsObject()));
        fixture.Handler.AfterResponse = cancellation.CancelAsync;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Provider.ListModelsAsync(fixture.Provider.DefaultEndpoint, cancellation.Token));
        Assert.Single(fixture.Handler.Requests);
    }

    private static HttpResponseMessage Json(JsonObject value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(value.ToJsonString(), Encoding.UTF8, "application/json")
    };

    private sealed record Request(Uri Uri, HttpMethod Method, string? Body);

    private sealed class Fixture : IDisposable
    {
        private readonly HttpClient client;

        public Handler Handler { get; }
        public IPlaygroundProvider Provider { get; }

        public Fixture(PlaygroundProviderKind kind, params HttpResponseMessage[] responses)
        {
            Handler = new(responses);
            client = new(Handler);
            Provider = PlaygroundProviderRegistry.Create(client, new Credentials()).Single(x => x.Kind == kind);
        }

        public void Dispose() => client.Dispose();
    }

    private sealed class Handler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> remaining = new(responses);

        public List<Request> Requests { get; } = [];
        public Func<Task>? AfterResponse;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Requests.Add(new(request.RequestUri!, request.Method, request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellation)));
            if (!remaining.TryDequeue(out var response))
                throw new InvalidOperationException("Unexpected synthetic GET; no network exists.");
            response.RequestMessage = request;
            if (AfterResponse is { } after) await after();
            return response;
        }
    }

    private sealed class Credentials : IPlaygroundCredentials
    {
        public Task<bool> HasAsync(PlaygroundProviderKind provider, string endpoint, CancellationToken cancellation) =>
            Task.FromResult(true);

        public Task<string?> ReadAsync(PlaygroundProviderKind provider, string endpoint, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult<string?>("synthetic-directory-key");
        }

        public Task SaveAsync(PlaygroundProviderKind provider, string endpoint, string key,
            CancellationToken cancellation) => throw new NotSupportedException();

        public Task ClearAsync(PlaygroundProviderKind provider, string endpoint, CancellationToken cancellation) =>
            throw new NotSupportedException();
    }
}
