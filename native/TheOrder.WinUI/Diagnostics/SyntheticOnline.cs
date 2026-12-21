using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace TheOrder.WinUI.Startup;

// Explicit DIAGNOSTICS + ONLINE_FIXTURE opt-in only. The normal client never installs this handler.
// Exercises the real transport/parser/VM/image decoder against synthetic HTTP responses, without networking.
public sealed class SyntheticOnline : HttpMessageHandler, IApiKeyStore
{
    public HttpClient Client { get; }
    private const int PageDelayMs = 550;
    private readonly bool slowConnection;
    private readonly bool recognitionFixture;

    public bool BoundaryFixture { get; }
    private TimeSpan clockOffset;
    private TaskCompletionSource? delayedCandidate;

    public DateTimeOffset Now => DateTimeOffset.UtcNow + clockOffset;

    public void DelayCandidate()
    {
        if (!BoundaryFixture) return;
        clockOffset += TimeSpan.FromMinutes(10);
        delayedCandidate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void ReleaseCandidate()
    {
        delayedCandidate?.TrySetResult();
        delayedCandidate = null;
    }

    public int DetailRequests { get; private set; }

    public SyntheticOnline(bool slowConnection = false, bool recognitionFixture = false, bool boundaryFixture = false)
    {
        this.slowConnection = slowConnection;
        this.recognitionFixture = recognitionFixture;
        BoundaryFixture = recognitionFixture && boundaryFixture;
        Client = new(this, false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Client.Dispose();
        base.Dispose(disposing);
    }

    private bool saved = true;
    private bool failedScrollContinuation;

    public Task<string?> ReadAsync(CancellationToken cancellation) =>
        Task.FromResult<string?>(saved ? "synthetic-only" : null);

    public Task<bool> HasCredentialAsync(CancellationToken cancellation) => Task.FromResult(saved);

    public Task SaveAsync(string secret, CancellationToken cancellation)
    {
        saved = true;
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellation)
    {
        saved = false;
        return Task.CompletedTask;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellation)
    {
        var uri = request.RequestUri!;
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => Uri.UnescapeDataString(pair[0]),
                pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : "");

        if (uri.Host == "images.example") return Cover(uri.AbsolutePath);
        if (Program.IsTest)
        {
            if (Program.Flag("PERSONAL_FIXTURE") && PersonalLibrary(uri, request.Method) is { } personal)
                return personal;
            if (await CatalogAsync(uri, query, cancellation) is { } page) return page;
        }

        return recognitionFixture
            ? await RecognitionAsync(uri, query, cancellation)
            : await SearchAsync(uri, query, cancellation);
    }

    private static HttpResponseMessage Cover(string path)
    {
        const string portrait =
            "iVBORw0KGgoAAAANSUhEUgAAACgAAAA8CAIAAACb22+3AAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZ" +
            "cwAADsMAAA7DAcdvqGQAAABUSURBVFhH7c2hFQAgDMTQA1HWY1gGRIPmBZOo9sxvMyuVVDJyHNf7eu/5lDCWMJYwljCW" +
            "MJYwljCWMJYwljCWMJYwljCWMJYwljCWMJYwljDWN3gDzZMCdFL7NuoAAAAASUVORK5CYII=";
        const string landscape =
            "iVBORw0KGgoAAAANSUhEUgAAADwAAAAoCAYAAACiu5n/AAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZ" +
            "cwAADsMAAA7DAcdvqGQAAACBSURBVGhD7c8xAYMAAMRA1FUJSuqhTmoLDbBHwLH8cHtynL/rfsPn+3/F0RClIcqGlYYo" +
            "G1YaomxYaYiyYaUhyoaVhigbVhqibFhpiLJhpSHKhpWGKBtWGqJsWGmIsmGlIcqGlYYoG1YaomxYaYiyYaUhyoaVhigb" +
            "VhqibFhpiPIAO6EzeKnXZYkAAAAASUVORK5CYII=";

        byte[] image = path switch
        {
            var p when p.Contains("alternative", StringComparison.Ordinal) => Convert.FromBase64String(landscape),
            var p when p.Contains("invalid", StringComparison.Ordinal) => [1, 2, 3],
            _ => Convert.FromBase64String(portrait)
        };
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) };
        response.Content.Headers.ContentType = new("image/png");
        return response;
    }

    private static HttpResponseMessage? PersonalLibrary(Uri uri, HttpMethod method)
    {
        if (uri.Host == "api.bgm.tv")
        {
            if (method != HttpMethod.Get) return ReadOnly();
            return uri.AbsolutePath switch
            {
                "/v0/me" => Json(new { id = 73, username = "fixture-bgm", nickname = "Fixture" }),
                "/v0/subjects/102" => Json(new
                {
                    id = 102, type = 4, name = "Readback Fixture", name_cn = "个人库测试作品", nsfw = false
                }),
                "/v0/users/fixture-bgm/collections" => BangumiCollection(),
                _ => null
            };
        }

        if (uri.Host != "api.vndb.org") return null;
        if (uri.AbsolutePath == "/kana/authinfo" && method == HttpMethod.Get)
            return Json(new { id = "u73", username = "fixture-vndb", permissions = new[] { "listread" } });
        if (method != HttpMethod.Post) return ReadOnly();
        return uri.AbsolutePath == "/kana/ulist" ? VndbList() : null;

        static HttpResponseMessage ReadOnly() => Json(new { error = "read-only fixture" }, 405);
    }

    private static HttpResponseMessage BangumiCollection()
    {
        var entry = new
        {
            subject_id = 102,
            subject_type = 4,
            type = 2,
            rate = 9,
            tags = new[] { "合成标签" },
            comment = "番组计划测试备注",
            @private = true,
            ep_status = 3,
            vol_status = 0,
            subject = new { id = 102, type = 4, name = "Readback Fixture", name_cn = "个人库测试作品" }
        };
        return Json(new { total = 1, limit = 50, offset = 0, data = new[] { entry } });
    }

    private static HttpResponseMessage VndbList()
    {
        var entry = new
        {
            id = "v103",
            vote = 84,
            vn = new { title = "Readback Fixture" },
            labels = new[] { new { id = 2, label = "Finished" } },
            releases = new[] { new { id = "r9", list_status = 2 } },
            notes = "VNDB 测试备注"
        };
        return Json(new { count = 1, more = false, results = new[] { entry } });
    }

    private async Task<HttpResponseMessage?> CatalogAsync(Uri uri, Dictionary<string, string> query,
        CancellationToken cancellation)
    {
        var path = uri.AbsolutePath;
        if (path.StartsWith("/v2/catalog/works/", StringComparison.Ordinal)
            && SyntheticNextMoe.MergeTarget(uri.Segments[^1]) is { } target)
            return Merged(target);
        if (path == "/v2/catalog/works/900086" && Program.Flag("PERSONAL_FIXTURE"))
            return Merged("900090");

        bool more = query.ContainsKey("cursor");
        switch (path)
        {
            case "/v2/catalog/works" when query.TryGetValue("q", out var term)
                && term is "motion" or "motion-scroll" or "motion-retry":
                await Task.Delay(PageDelayMs, cancellation);
                return MotionPage(term, more);
            case "/v2/catalog/rankings":
                await Task.Delay(PageDelayMs, cancellation);
                return Rankings(query["by"], query["metric"], more);
            case "/v2/news":
                await Task.Delay(PageDelayMs, cancellation);
                return News(query.GetValueOrDefault("lane", "news"), more);
            case "/v2/catalog/walkthroughs" when Program.Flag("WALKTHROUGH_TEST")
                && query.GetValueOrDefault("work_id") == "53":
                await Task.Delay(PageDelayMs, cancellation);
                return Json(new
                {
                    items = new[] { new { id = "900001", work_id = "53", source = "合成攻略", lang = "zh-Hans" } }
                });
            case "/v2/catalog/walkthroughs/900001" when Program.Flag("WALKTHROUGH_TEST"):
                await Task.Delay(PageDelayMs, cancellation);
                return Walkthrough();
            case "/v2/catalog/calendar" when query.TryGetValue("month", out var month):
                await Task.Delay(slowConnection ? 20_000 : PageDelayMs, cancellation);
                return Calendar(month);
            default:
                return null;
        }

        static HttpResponseMessage Merged(string id) =>
            Json(new { @object = "work", code = "ENTITY_MERGED", current_id = id }, 404);
    }

    private HttpResponseMessage MotionPage(string term, bool more)
    {
        if (term == "motion-retry" && !more) failedScrollContinuation = false;
        if (term == "motion-retry" && more && !failedScrollContinuation)
        {
            failedScrollContinuation = true;
            return Json(new { @object = "malformed-page" });
        }
        var ids = term != "motion"
            ? Enumerable.Range(more ? 21 : 1, more ? 4 : 20)
                .Select(id => id.ToString(CultureInfo.InvariantCulture))
            : more ? new[] { "2", "3" } : new[] { "1", "2" };
        return Json(new
        {
            @object = "list",
            items = ids.Select(Work),
            next_cursor = more ? null : "cur_motion"
        });
    }

    private static HttpResponseMessage Rankings(string by, string metric, bool more)
    {
        return Json(new
        {
            @object = "list",
            by,
            metric,
            unit = by == "consensus" ? "deviation" : "native",
            items = Enumerable.Range(more ? 3 : 1, 2).Select(rank => new
            {
                @object = "ranking_entry",
                rank,
                value = by switch
                {
                    "consensus" or "erogamescape" or "howlongtobeat" => 91 - rank,
                    "dlsite" => 5m - rank / 10m,
                    _ => 9.1m - rank / 10m
                },
                work = Work(rank.ToString(CultureInfo.InvariantCulture))
            }),
            next_cursor = more ? null : "cur_motion"
        });
    }

    private static HttpResponseMessage News(string lane, bool more)
    {
        return Json(new
        {
            @object = "list",
            items = Enumerable.Range(more ? 3 : 1, 2).Select(id => new
            {
                @object = "news_item",
                id = id.ToString(CultureInfo.InvariantCulture),
                title = $"合成资讯 {id}",
                summary = "用于验证资讯加载和分页。",
                lane,
                source = new { display_name = "合成资讯来源", attribution = "合成转载署名" },
                published_at = "2026-11-07T12:00:00Z"
            }),
            next_cursor = more ? null : "cur_motion"
        });
    }

    private static HttpResponseMessage Walkthrough()
    {
        var route = new
        {
            key = "route",
            section_key = "main",
            from_node = new { node_type = "entry", key = "start" },
            to_node = new { node_type = "ending", key = "end" },
            steps = new[] { new { step_type = "choice", text = "沿着灯光继续前进" } }
        };
        return Json(new
        {
            id = "900001",
            work_id = "53",
            source = "合成攻略",
            lang = "zh-Hans",
            chart = new
            {
                sections = new[] { new { key = "main", title = "合成路线" } },
                entries = new[] { new { key = "start", label = "START" } },
                saves = Array.Empty<object>(),
                endings = new[] { new { key = "end", name = "END" } },
                segments = new[] { route }
            }
        });
    }

    private HttpResponseMessage Calendar(string month)
    {
        return Json(new
        {
            @object = "list",
            items = Enumerable.Range(1, 100).Select(id => new
            {
                @object = "work",
                id = id.ToString(CultureInfo.InvariantCulture),
                display_name = $"合成发售作品 {id}",
                medium = "galgame",
                content_limit = "sfw",
                cover = new { url = "https://images.example/calendar.png" },
                release_date = month + (id == 100 ? "-21" : "-20"),
                release_date_precision = "day"
            }),
            meta = new
            {
                today = Now.ToOffset(TimeSpan.FromHours(9)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            }
        });
    }

    private async Task<HttpResponseMessage> RecognitionAsync(Uri uri, Dictionary<string, string> query,
        CancellationToken cancellation)
    {
        var q = query.GetValueOrDefault("q");
        if (q?.Contains("離線", StringComparison.Ordinal) == true)
            throw new HttpRequestException("synthetic offline");
        if (q?.Contains("遅延", StringComparison.Ordinal) == true)
            await Task.Delay(20000, cancellation);
        if (uri.AbsolutePath.EndsWith("/search", StringComparison.Ordinal))
        {
            string[] ids = q switch
            {
                null => [],
                _ when q.Contains("双子", StringComparison.Ordinal) => ["210", "211"],
                _ when q.Contains("第2章", StringComparison.Ordinal) => ["220"],
                _ when q.Contains("星空", StringComparison.Ordinal) => BoundaryFixture ? ["200", "201"] : ["200"],
                _ => []
            };
            return Json(new
            {
                @object = "list",
                items = ids.Select(SearchResult)
            });
        }
        if (query.TryGetValue("ids", out var idsQuery))
            return Json(new { @object = "list", items = idsQuery.Split(',').Select(RecognitionWork) });
        if (query.ContainsKey("refs") || uri.AbsolutePath.EndsWith("/releases", StringComparison.Ordinal)
            || query.ContainsKey("limit"))
            return Json(new { @object = "list", items = Array.Empty<object>() });

        DetailRequests++;
        string workId = uri.Segments.Last();
        // Deliberately return after cancellation to exercise real transport/Presentation rejection.
        if (workId == "200" && delayedCandidate is { } delay) await delay.Task;
        if (workId == "404") return Json(new { code = "NOT_FOUND" }, 404);
        return Json(RecognitionWork(workId == "86" ? "90" : workId));
    }

    private async Task<HttpResponseMessage> SearchAsync(Uri uri, Dictionary<string, string> query,
        CancellationToken cancellation)
    {
        var q = query.GetValueOrDefault("q");
        if (q == "offline") throw new HttpRequestException("synthetic unavailable");
        if (q == "unauthorized") return Json(new { code = "EXPIRED_API_KEY" }, 401);
        if (q == "rate")
        {
            var response = Json(new { code = "RATE_LIMITED" }, 429);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(60));
            return response;
        }
        // Leave enough time for observable desktop interaction, still below the shared 45 s deadline.
        if (q is "slow" or "A") await Task.Delay(40000, cancellation);
        if (uri.AbsolutePath.EndsWith("/search", StringComparison.Ordinal))
        {
            bool more = query.ContainsKey("cursor");
            string[] ids = q switch
            {
                "empty" => [],
                "invalid-cover" => ["99"],
                "mismatched-detail" => ["86"],
                "slow-detail" => ["87"],
                _ => more ? ["2", "3"] : ["1", "2"]
            };
            return Json(new
            {
                @object = "list",
                items = ids.Select(SearchResult),
                next_cursor = more || q is "empty" or "invalid-cover" ? null : "cur_page2"
            });
        }
        if (query.TryGetValue("ids", out var joined))
            return Json(new
            {
                @object = "list",
                items = joined.Split(',')
                    .Where(id => !Program.IsTest || SyntheticNextMoe.MergeTarget(id) is null)
                    .Reverse()
                    .Select(Work)
            });
        if (query.ContainsKey("limit"))
        {
            if (slowConnection) await Task.Delay(40000, cancellation);
            return Json(new { @object = "list", items = Array.Empty<object>() });
        }
        DetailRequests++;
        var id = uri.Segments.Last();
        if (id == "87") await Task.Delay(40000, cancellation);
        return Json(Work(id == "86" ? "90" : id));
    }

    private static object SearchResult(string id) => new { @object = "search_result", target_object = "work", id };

    private static object Work(string id) => new
    {
        @object = "work",
        id,
        display_name = "合成在线作品 " + id,
        medium = "galgame",
        content_limit = "sfw",
        cover = new { url = "https://images.example/" + (id == "99" ? "invalid" : "cover") + ".png" },
        covers = ArtworkChoices(),
        intros = new[] { new { lang = "zh-Hans", value = "这是隔离验收使用的虚构作品。资料按需加载；加入愿望单后可离线查看与编辑。" } },
        companies = new[] { new { attribution_role = "developer", display_name = "Synthetic Studio" } }
    };

    private static object RecognitionWork(string id) => new
    {
        @object = "work",
        id,
        display_name = id is "210" or "211" ? "双子の庭" : id == "220" ? "航路 第1章" : "星空の航路",
        cover = new { url = "https://images.example/cover.png" },
        covers = ArtworkChoices(),
        refs = new[]
        {
            new
            {
                source = "steam",
                external_id = id is "200" or "201"
                    ? "123456"
                    : id == "210" ? "210001" : id == "211" ? "211001" : "220001"
            }
        },
        intros = new[] { new { lang = "zh-Hans", value = "Phase 4B 虚构识别语料，候选编号 " + id + "，仅用于独立资料验收。" } },
        companies = new[] { new { attribution_role = "developer", display_name = "Synthetic Studio" } }
    };

    private static object[] ArtworkChoices() =>
    [
        new
        {
            id = "1", url = "https://images.example/cover.png",
            width = 40, height = 60, vote_count = 0, sexual = "safe"
        },
        new
        {
            id = "2", url = "https://images.example/alternative.png",
            width = 60, height = 40, vote_count = 200, sexual = "safe"
        }
    ];

    private static HttpResponseMessage Json(object value, int status = 200) => new((HttpStatusCode)status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}
