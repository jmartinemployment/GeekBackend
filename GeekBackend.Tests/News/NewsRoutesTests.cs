using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Auth;
using GeekAPI.Controllers.News;
using GeekRepository.Controllers.News;
using GeekRepository.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.News;

/// <summary>
/// The news routes are the contract: GeekRepository declares exactly these under repo/news, GeekAPI's proxy declares the
/// same ones under api/news, and each proxy route forwards to the store route of the same name. A path typed wrongly on
/// one side would otherwise fail only when the aggregator calls it.
/// </summary>
public class NewsRoutesTests
{
    /// <summary>The contract's routes, relative to the root of each controller: verb, then template.</summary>
    private static readonly string[] Contract =
    [
        "POST feeds",
        "GET feeds/enabled",
        "POST runs",
        "POST runs/{id}/complete",
        "POST runs/{id}/fail",
        "POST runs/{id}/feeds",
        "POST articles",
        "POST articles/{id}/resolved-url",
        "POST articles/{id}/skipped",
        "POST articles/{id}/verified",
        "GET runs/{id}/verified",
        "GET verified",
        "POST deliveries",
    ];

    /// <summary>The batch queue's routes: the aggregator's queue, and the crawl machine's claim and finish.</summary>
    private static readonly string[] BatchRoutes = ["POST batches", "POST batches/claim", "POST batches/{id}/finish"];

    /// <summary>Geek-News-v2 routes for clusters, scores, editions, unseen filtering, recent items, and run lookup.</summary>
    private static readonly string[] V2Routes =
    [
        "GET runs/{id}",
        "POST v2/runs/{id}/feeds",
        "POST v2/items",
        "POST v2/items/filter-unseen",
        "GET v2/items/recent",
        "POST articles/filter-unseen",
        "GET items/recent",
        "POST clusters",
        "GET clusters",
        "POST scores",
        "GET scores",
        "POST editions",
        "GET editions/recent",
        "GET editions/latest",
    ];

    private static readonly string[] FeedRoutes = ["POST /repo/news/feeds", "GET /repo/news/feeds/enabled"];

    [Fact]
    public void The_store_declares_exactly_the_contract_routes_under_repo_news()
    {
        Assert.Equal("repo/news", RootOf(typeof(NewsController)));
        Assert.Equal(
            Contract.Concat(BatchRoutes).Concat(V2Routes).OrderBy(r => r, StringComparer.Ordinal),
            Declared(typeof(NewsController)).OrderBy(r => r, StringComparer.Ordinal));
    }

    [Fact]
    public void The_proxy_declares_exactly_the_contract_routes_under_api_news()
    {
        Assert.Equal("api/news", RootOf(typeof(NewsProxyController)));
        Assert.Equal(
            Contract.Concat(BatchRoutes).Concat(V2Routes).OrderBy(r => r, StringComparer.Ordinal),
            Declared(typeof(NewsProxyController)).OrderBy(r => r, StringComparer.Ordinal));
    }

    [Fact]
    public void Every_proxy_route_forwards_to_the_store_route_of_the_same_name()
    {
        var store = Declared(typeof(NewsController)).ToHashSet(StringComparer.Ordinal);
        Assert.All(Declared(typeof(NewsProxyController)), route => Assert.Contains(route, store));
    }

    [Fact]
    public void The_proxy_requires_an_api_key_and_admits_only_the_news_aggregator()
    {
        Assert.NotEmpty(typeof(NewsProxyController).GetCustomAttributes<RequireApiKeyAttribute>());
        Assert.Equal("geek-news-aggregator", NewsProxyController.Caller);
    }

    [Fact]
    public void The_crawler_is_a_caller_of_its_own_and_is_named_geek_crawler_news()
    {
        Assert.Equal("geek-crawler-news", NewsProxyController.CrawlerCaller);
        Assert.NotEqual(NewsProxyController.Caller, NewsProxyController.CrawlerCaller);
    }

    [Theory]
    [InlineData("POST", "/api/news/feeds")]
    [InlineData("GET", "/api/news/feeds/enabled")]
    [InlineData("POST", "/api/news/runs")]
    [InlineData("POST", "/api/news/runs/3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10/complete")]
    [InlineData("POST", "/api/news/articles/3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10/verified")]
    [InlineData("GET", "/api/news/verified")]
    [InlineData("POST", "/api/news/deliveries")]
    [InlineData("POST", "/api/news/batches")]
    [InlineData("POST", "/api/news/batches/claim")]
    [InlineData("POST", "/api/news/batches/3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10/finish")]
    [InlineData("GET", "/api/news/runs/3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10")]
    [InlineData("POST", "/api/news/v2/runs/3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10/feeds")]
    [InlineData("POST", "/api/news/v2/items")]
    [InlineData("POST", "/api/news/v2/items/filter-unseen")]
    [InlineData("GET", "/api/news/v2/items/recent")]
    [InlineData("POST", "/api/news/articles/filter-unseen")]
    [InlineData("GET", "/api/news/items/recent")]
    [InlineData("POST", "/api/news/clusters")]
    [InlineData("GET", "/api/news/clusters")]
    [InlineData("POST", "/api/news/scores")]
    [InlineData("GET", "/api/news/scores")]
    [InlineData("POST", "/api/news/editions")]
    [InlineData("GET", "/api/news/editions/recent")]
    [InlineData("GET", "/api/news/editions/latest")]
    public void The_contract_paths_match_a_declared_route_under_their_verb(string verb, string path)
    {
        // Routing matches a request by verb and path, so a route declared under another verb would not match here.
        var matched = Declared(typeof(NewsProxyController))
            .Select(route => route.Split(' ', 2))
            .Any(parts => parts[0] == verb && MatchesTemplate(parts[1], path));
        Assert.True(matched, $"{verb} {path} matches no declared route");
    }

    [Fact]
    public async Task The_news_aggregator_is_forwarded_to_each_store_route_with_the_same_verb()
    {
        var recorder = new Recorder(HttpStatusCode.OK);
        var proxy = NewProxy(recorder, Caller("geek-news-aggregator"));

        await proxy.AddFeed(CancellationToken.None);
        await proxy.EnabledFeeds(CancellationToken.None);

        Assert.Equal(
            FeedRoutes,
            recorder.Calls.Select(c => $"{c.Method} {c.PathAndQuery}"));
    }

    [Fact]
    public async Task V2_routes_are_forwarded_for_the_news_aggregator_with_exact_paths_and_queries()
    {
        var id = Guid.Parse("3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10");
        var recorder = new Recorder(HttpStatusCode.OK);
        var proxy = NewProxy(recorder, Caller("geek-news-aggregator"));

        await proxy.GetRun(id, CancellationToken.None);
        await proxy.RecordV2FeedResult(id, CancellationToken.None);
        await proxy.SaveV2Items(CancellationToken.None);
        await proxy.FilterUnseenV2Items(CancellationToken.None);
        await proxy.RecentV2Items(48, CancellationToken.None);
        await proxy.FilterUnseen(CancellationToken.None);
        await proxy.RecentItems(48, CancellationToken.None);
        await proxy.SaveClusters(CancellationToken.None);
        await proxy.GetClusters("run-1", CancellationToken.None);
        await proxy.SaveScores(CancellationToken.None);
        await proxy.GetScores("run-1", CancellationToken.None);
        await proxy.SaveEdition(CancellationToken.None);
        await proxy.RecentEditions(5, CancellationToken.None);
        await proxy.LatestEdition(CancellationToken.None);

        Assert.Equal(
            new[]
            {
                $"GET /repo/news/runs/{id}",
                $"POST /repo/news/v2/runs/{id}/feeds",
                "POST /repo/news/v2/items",
                "POST /repo/news/v2/items/filter-unseen",
                "GET /repo/news/v2/items/recent?hours=48",
                "POST /repo/news/articles/filter-unseen",
                "GET /repo/news/items/recent?hours=48",
                "POST /repo/news/clusters",
                "GET /repo/news/clusters?run_id=run-1",
                "POST /repo/news/scores",
                "GET /repo/news/scores?run_id=run-1",
                "POST /repo/news/editions",
                "GET /repo/news/editions/recent?limit=5",
                "GET /repo/news/editions/latest",
            },
            recorder.Calls.Select(c => $"{c.Method} {c.PathAndQuery}"));
    }

    [Fact]
    public async Task V2_items_and_run_feeds_round_trip_full_fields()
    {
        var options = new DbContextOptionsBuilder<NewsDbContext>()
            .UseInMemoryDatabase($"news-v2-items-{Guid.NewGuid():N}")
            .Options;
        var runId = Guid.NewGuid();
        await using (var seed = new NewsDbContext(options))
        {
            seed.CollectionRuns.Add(new NewsCollectionRunRow
            {
                Id = runId,
                StartedAt = DateTimeOffset.UtcNow,
                Status = NewsRunStatuses.Running,
            });
            await seed.SaveChangesAsync();
        }

        await using var db = new NewsDbContext(options);
        var controller = new NewsController(db);

        var feedResult = await controller.RecordV2FeedResult(runId, new NewsV2RunFeedRequest
        {
            SourceName = "OpenAI Blog",
            Status = "ok",
            ItemsCount = 3,
        }, CancellationToken.None);
        Assert.IsType<NoContentResult>(feedResult);

        using var metaDoc = JsonDocument.Parse("""{"author":"Jane"}""");
        var saveResult = await controller.SaveV2Items(new NewsV2SaveItemsRequest
        {
            RunId = runId.ToString("D"),
            Items =
            [
                new NewsV2RawItemDto
                {
                    Id = "item-1",
                    SourceName = "OpenAI Blog",
                    SourceKind = "rss",
                    Title = "Agent SDK",
                    Url = "https://example.com/agent-sdk",
                    PublishedAt = DateTimeOffset.UtcNow,
                    Summary = "Short summary",
                    Content = "Full content",
                    Metadata = metaDoc.RootElement.Clone(),
                }
            ],
        }, CancellationToken.None);
        Assert.IsType<NoContentResult>(saveResult);

        var filterOk = Assert.IsType<OkObjectResult>(await controller.FilterUnseenV2Items(new NewsV2FilterUnseenRequest
        {
            Items =
            [
                new NewsV2RawItemDto { Id = "item-1", Url = "https://example.com/agent-sdk" },
                new NewsV2RawItemDto { Id = "item-2", Url = "https://example.com/new-story" },
            ],
        }, CancellationToken.None));
        var filterPayload = Assert.IsType<NewsV2FilterUnseenResponse>(filterOk.Value);
        Assert.Equal(["item-2"], filterPayload.UnseenIds);

        var recentOk = Assert.IsType<OkObjectResult>(await controller.RecentV2Items(72, CancellationToken.None));
        var recentPayload = Assert.IsType<NewsV2RecentItemsResponse>(recentOk.Value);
        var recent = Assert.Single(recentPayload.Items);
        Assert.Equal("Agent SDK", recent.Title);
        Assert.Equal("Short summary", recent.Summary);
        Assert.Equal("Full content", recent.Content);
        Assert.Equal("Jane", recent.Metadata.GetProperty("author").GetString());
    }

    [Fact]
    public async Task GetClusters_and_GetScores_filter_by_run_id()
    {
        var options = new DbContextOptionsBuilder<NewsDbContext>()
            .UseInMemoryDatabase($"news-v2-cs-{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new NewsDbContext(options))
        {
            seed.NewsClusters.AddRange(
                new NewsClusterRow
                {
                    Id = "c1",
                    RunId = "run-a",
                    Topic = "Agents",
                    RepresentativeTitle = "Cluster A",
                    SourceUrls = ["https://example.com/a"],
                    Items = "[]",
                    CreatedAt = DateTimeOffset.UtcNow,
                },
                new NewsClusterRow
                {
                    Id = "c2",
                    RunId = "run-b",
                    Topic = "Other",
                    RepresentativeTitle = "Cluster B",
                    SourceUrls = ["https://example.com/b"],
                    Items = "[]",
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            seed.NewsClusterScores.AddRange(
                new NewsClusterScoreRow
                {
                    Id = Guid.NewGuid(),
                    ClusterId = "c1",
                    RunId = "run-a",
                    Score = 8.5,
                    Rationale = "Good",
                    CreatedAt = DateTimeOffset.UtcNow,
                },
                new NewsClusterScoreRow
                {
                    Id = Guid.NewGuid(),
                    ClusterId = "c2",
                    RunId = "run-b",
                    Score = 4.0,
                    Rationale = "Low",
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            await seed.SaveChangesAsync();
        }

        await using var db = new NewsDbContext(options);
        var controller = new NewsController(db);

        var clustersOk = Assert.IsType<OkObjectResult>(await controller.GetClusters("run-a", CancellationToken.None));
        var clustersPayload = Assert.IsType<NewsV2ClustersResponse>(clustersOk.Value);
        Assert.Equal("c1", Assert.Single(clustersPayload.Clusters).Id);

        var scoresOk = Assert.IsType<OkObjectResult>(await controller.GetScores("run-a", CancellationToken.None));
        var scoresPayload = Assert.IsType<NewsV2ScoresResponse>(scoresOk.Value);
        Assert.Equal("c1", Assert.Single(scoresPayload.Scores).ClusterId);
    }

    [Fact]
    public async Task CompleteRun_preserves_skipped_no_qualifying_items_status()
    {
        var options = new DbContextOptionsBuilder<NewsDbContext>()
            .UseInMemoryDatabase($"news-complete-{Guid.NewGuid():N}")
            .Options;
        var runId = Guid.NewGuid();
        await using (var seed = new NewsDbContext(options))
        {
            seed.CollectionRuns.Add(new NewsCollectionRunRow
            {
                Id = runId,
                StartedAt = DateTimeOffset.UtcNow,
                Status = NewsRunStatuses.Running,
            });
            await seed.SaveChangesAsync();
        }

        await using var db = new NewsDbContext(options);
        var controller = new NewsController(db);
        var result = await controller.CompleteRun(runId, new NewsRunCompleteRequest
        {
            Status = NewsRunStatuses.SkippedNoQualifyingItems,
            SourcesFetched = 3,
            RawItemsCount = 10,
            QualifiedCount = 0,
            EditionPublished = false,
        }, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        var saved = await db.CollectionRuns.SingleAsync(r => r.Id == runId);
        Assert.Equal(NewsRunStatuses.SkippedNoQualifyingItems, saved.Status);
        Assert.Null(saved.Error);
    }

    [Fact]
    public async Task RecentItems_serializes_metadata_as_empty_object_never_null()
    {
        var options = new DbContextOptionsBuilder<NewsDbContext>()
            .UseInMemoryDatabase($"news-recent-{Guid.NewGuid():N}")
            .Options;
        await using (var seed = new NewsDbContext(options))
        {
            seed.DiscoveredArticles.Add(new NewsDiscoveredArticleRow
            {
                Id = Guid.NewGuid(),
                UrlHash = [1, 2, 3],
                Topic = "ai",
                FeedItemUrl = "https://example.com/item-1",
                FeedId = Guid.NewGuid(),
                RunId = Guid.NewGuid(),
                DiscoveredAt = DateTimeOffset.UtcNow,
                Status = NewsArticleStatuses.Discovered,
                Headline = "Item 1",
            });
            await seed.SaveChangesAsync();
        }

        await using var db = new NewsDbContext(options);
        var controller = new NewsController(db);
        var ok = Assert.IsType<OkObjectResult>(await controller.RecentItems(72, CancellationToken.None));
        var payload = Assert.IsType<NewsV2RecentItemsResponse>(ok.Value);
        var item = Assert.Single(payload.Items);
        Assert.Equal(JsonValueKind.Object, item.Metadata.ValueKind);
        var json = JsonSerializer.Serialize(payload);
        Assert.Contains("\"metadata\":{}", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ids_in_the_route_are_forwarded_into_the_store_route()
    {
        var id = Guid.Parse("3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10");
        var recorder = new Recorder(HttpStatusCode.NoContent);
        var proxy = NewProxy(recorder, Caller("geek-news-aggregator"));

        await proxy.CompleteRun(id, CancellationToken.None);
        await proxy.FailRun(id, CancellationToken.None);
        await proxy.RecordFeedResult(id, CancellationToken.None);
        await proxy.VerifiedForRun(id, CancellationToken.None);

        Assert.Equal(
            new[]
            {
                $"POST /repo/news/runs/{id}/complete",
                $"POST /repo/news/runs/{id}/fail",
                $"POST /repo/news/runs/{id}/feeds",
                $"GET /repo/news/runs/{id}/verified",
            },
            recorder.Calls.Select(c => $"{c.Method} {c.PathAndQuery}"));
    }

    [Fact]
    public async Task The_topic_and_since_query_is_forwarded_escaped()
    {
        var recorder = new Recorder(HttpStatusCode.OK);
        var proxy = NewProxy(recorder, Caller("geek-news-aggregator"));

        await proxy.VerifiedSince("ai & ml", "2026-12-01T00:00:00Z", CancellationToken.None);

        Assert.Equal(
            "GET /repo/news/verified?topic=ai%20%26%20ml&since=2026-12-01T00%3A00%3A00Z",
            $"{recorder.Calls.Single().Method} {recorder.Calls.Single().PathAndQuery}");
    }

    [Fact]
    public async Task A_request_body_is_passed_to_the_store_unchanged()
    {
        var body = """[{"articleId":"3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10","consumer":"geek-crawler","status":"handed_off"}]""";
        var recorder = new Recorder(HttpStatusCode.NoContent);
        var proxy = NewProxy(recorder, Caller("geek-news-aggregator"), body);

        await proxy.RecordDeliveries(CancellationToken.None);

        Assert.Equal(body, recorder.Calls.Single().Body);
        Assert.Equal("application/json", recorder.Calls.Single().ContentType);
    }

    [Theory]
    [InlineData("geek-crawler")]
    [InlineData("geek-receptionist")]
    [InlineData("")]
    public async Task Any_other_caller_is_refused_and_the_store_is_not_called(string caller)
    {
        var recorder = new Recorder(HttpStatusCode.OK);
        var context = caller.Length == 0 ? new DefaultHttpContext() : Caller(caller);
        var proxy = NewProxy(recorder, context);

        await proxy.AddFeed(CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Empty(recorder.Calls);
    }

    private static readonly Guid BatchId = Guid.Parse("3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10");

    private const string CollectionRunId = "9a4b1c2d-3e4f-4a5b-8c6d-7e8f9a0b1c2d";

    /// <summary>A batch as the aggregator sends it: two articles, each with its url, aggregatorArticleId and source.</summary>
    private const string QueuedBatch =
        """{"collectionRunId":"9a4b1c2d-3e4f-4a5b-8c6d-7e8f9a0b1c2d","topic":"ai","articles":[""" +
        """{"url":"https://example.com/ai/one","aggregatorArticleId":"6f1c0d2e-3a4b-4c5d-8e6f-7a8b9c0d1e2f","source":{"schemaType":"NewsArticle","headline":"One"}},""" +
        """{"url":"https://example.com/ai/two","aggregatorArticleId":"7a2d1e3f-4b5c-4d6e-9f70-8b9c0d1e2f3a","source":{"schemaType":"NewsArticle","headline":"Two"}}]}""";

    private static readonly string[] QueuedArticleIds =
        ["6f1c0d2e-3a4b-4c5d-8e6f-7a8b9c0d1e2f", "7a2d1e3f-4b5c-4d6e-9f70-8b9c0d1e2f3a"];

    [Theory]
    [InlineData("geek-crawler-news")]
    [InlineData("geek-crawler")]
    [InlineData("")]
    public async Task Only_the_news_aggregator_queues_a_batch(string caller)
    {
        var recorder = new Recorder(HttpStatusCode.OK);
        var context = caller.Length == 0 ? new DefaultHttpContext() : Caller(caller);

        await NewProxy(recorder, context, QueuedBatch).QueueBatch(CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Empty(recorder.Calls);
    }

    [Theory]
    [InlineData("geek-news-aggregator")]
    [InlineData("geek-receptionist")]
    [InlineData("")]
    public async Task Only_the_crawler_claims_and_finishes_a_batch(string caller)
    {
        var recorder = new Recorder(HttpStatusCode.NoContent);
        var claimContext = caller.Length == 0 ? new DefaultHttpContext() : Caller(caller);
        var finishContext = caller.Length == 0 ? new DefaultHttpContext() : Caller(caller);

        await NewProxy(recorder, claimContext, """{"claimedBy":"crawl-1"}""").ClaimBatch(CancellationToken.None);
        await NewProxy(recorder, finishContext, """{"claimedBy":"crawl-1"}""").FinishBatch(BatchId, CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, claimContext.Response.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, finishContext.Response.StatusCode);
        Assert.Empty(recorder.Calls);
    }

    [Fact]
    public async Task The_crawler_claims_a_batch_and_finishes_it_through_the_store_routes()
    {
        var recorder = new Recorder(HttpStatusCode.NoContent);
        var claimed = Caller("geek-crawler-news");
        var finished = Caller("geek-crawler-news");

        await NewProxy(recorder, claimed, """{"claimedBy":"crawl-1"}""").ClaimBatch(CancellationToken.None);
        await NewProxy(recorder, finished, """{"claimedBy":"crawl-1"}""").FinishBatch(BatchId, CancellationToken.None);

        Assert.Equal(
            new[] { "POST /repo/news/batches/claim", $"POST /repo/news/batches/{BatchId}/finish" },
            recorder.Calls.Select(c => $"{c.Method} {c.PathAndQuery}"));
        Assert.Equal("""{"claimedBy":"crawl-1"}""", recorder.Calls[0].Body);
        Assert.Equal(StatusCodes.Status204NoContent, claimed.Response.StatusCode);
    }

    [Fact]
    public async Task A_finish_the_store_refuses_is_passed_back_with_its_status()
    {
        var recorder = new Recorder(HttpStatusCode.Conflict);
        var context = Caller("geek-crawler-news");

        await NewProxy(recorder, context, """{"claimedBy":"crawl-2"}""").FinishBatch(BatchId, CancellationToken.None);

        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
    }

    [Fact]
    public async Task A_queued_batch_is_forwarded_unchanged_and_answered_202_with_each_article_accepted_under_the_batch()
    {
        var queued = Guid.Parse("c0ffee00-0000-4000-8000-000000000001");
        var recorder = new Recorder(HttpStatusCode.OK, $$"""{"batchId":"{{queued}}","accepted":true}""");
        var context = Caller("geek-news-aggregator");

        await NewProxy(recorder, context, QueuedBatch).QueueBatch(CancellationToken.None);

        var forwarded = recorder.Calls.Single();
        Assert.Equal("POST /repo/news/batches", $"{forwarded.Method} {forwarded.PathAndQuery}");
        Assert.Equal(QueuedBatch, forwarded.Body);

        Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
        var answer = await ReadAnswer(context);
        Assert.Equal(CollectionRunId, answer.GetProperty("newsBatchId").GetString());
        Assert.Equal(
            QueuedArticleIds,
            answer.GetProperty("accepted").EnumerateArray().Select(a => a.GetProperty("aggregatorArticleId").GetString()));
        Assert.All(
            answer.GetProperty("accepted").EnumerateArray(),
            a => Assert.Equal(queued.ToString("D"), a.GetProperty("runId").GetString()));
        Assert.Empty(answer.GetProperty("duplicates").EnumerateArray());
        Assert.Empty(answer.GetProperty("rejected").EnumerateArray());
    }

    [Fact]
    public async Task A_batch_already_queued_is_answered_202_with_its_articles_as_duplicates_under_the_queued_batch()
    {
        var queued = Guid.Parse("c0ffee00-0000-4000-8000-000000000002");
        var recorder = new Recorder(HttpStatusCode.OK, $$"""{"batchId":"{{queued}}","accepted":false}""");
        var context = Caller("geek-news-aggregator");

        await NewProxy(recorder, context, QueuedBatch).QueueBatch(CancellationToken.None);

        Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
        var answer = await ReadAnswer(context);
        Assert.Empty(answer.GetProperty("accepted").EnumerateArray());
        Assert.Equal(2, answer.GetProperty("duplicates").GetArrayLength());
        Assert.All(
            answer.GetProperty("duplicates").EnumerateArray(),
            d => Assert.Equal(queued.ToString("D"), d.GetProperty("runId").GetString()));
    }

    [Fact]
    public async Task A_batch_the_store_refuses_is_answered_with_the_store_refusal_and_is_not_queued()
    {
        const string refusal = "\"A batch needs its topic.\"";
        var recorder = new Recorder(HttpStatusCode.BadRequest, refusal);
        var context = Caller("geek-news-aggregator");

        await NewProxy(recorder, context, QueuedBatch).QueueBatch(CancellationToken.None);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal(refusal, await ReadText(context));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"topic":"ai","articles":[{"aggregatorArticleId":"6f1c0d2e-3a4b-4c5d-8e6f-7a8b9c0d1e2f"}]}""")]
    [InlineData("""{"collectionRunId":"9a4b1c2d-3e4f-4a5b-8c6d-7e8f9a0b1c2d","topic":"ai","articles":[{"url":"https://example.com"}]}""")]
    [InlineData("""{"collectionRunId":"9a4b1c2d-3e4f-4a5b-8c6d-7e8f9a0b1c2d","topic":"ai","articles":[]}""")]
    public async Task A_batch_the_proxy_cannot_answer_for_is_refused_before_the_store_is_called(string body)
    {
        var recorder = new Recorder(HttpStatusCode.OK);
        var context = Caller("geek-news-aggregator");

        await NewProxy(recorder, context, body).QueueBatch(CancellationToken.None);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Empty(recorder.Calls);
        var error = JsonDocument.Parse(await ReadText(context)).RootElement;
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
    }

    private static async Task<JsonElement> ReadAnswer(DefaultHttpContext context) =>
        JsonDocument.Parse(await ReadText(context)).RootElement.Clone();

    private static async Task<string> ReadText(DefaultHttpContext context)
    {
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private sealed record Call(HttpMethod Method, string PathAndQuery, string? Body, string? ContentType);

    private sealed class Recorder(HttpStatusCode status, string? responseBody = null) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(new Call(request.Method, request.RequestUri!.PathAndQuery, body, request.Content?.Headers.ContentType?.MediaType));
            var response = new HttpResponseMessage(status);
            if (responseBody is not null)
                response.Content = new StringContent(responseBody, Encoding.UTF8, "application/json");
            return response;
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("http://repo.test/") };
    }

    private static NewsProxyController NewProxy(Recorder recorder, HttpContext context, string? body = null)
    {
        // DefaultHttpContext discards the response body unless one is set, and the answers are read back from it.
        context.Response.Body = new MemoryStream();
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = "application/json";
        }

        return new NewsProxyController(new Factory(recorder))
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
    }

    private static DefaultHttpContext Caller(string caller)
    {
        var context = new DefaultHttpContext();
        context.Items[ApiCallerKeys.CallerItem] = caller;
        return context;
    }

    private static string RootOf(Type controller) =>
        controller.GetCustomAttribute<RouteAttribute>()!.Template;

    /// <summary>Every declared route as "VERB template", the template relative to the controller's root and its constraints removed.</summary>
    private static IEnumerable<string> Declared(Type controller)
    {
        foreach (var method in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            foreach (var attribute in method.GetCustomAttributes<HttpMethodAttribute>())
            {
                var template = Regex.Replace(attribute.Template!, @"\{(\w+):[^}]+\}", "{$1}");
                yield return $"{attribute.HttpMethods.Single()} {template}";
            }
        }
    }

    /// <summary>Whether a relative template such as "runs/{id}/verified" matches a request path, its parameters matching any one segment.</summary>
    private static bool MatchesTemplate(string template, string path)
    {
        var relative = path.StartsWith("/api/news/", StringComparison.Ordinal) ? path["/api/news/".Length..] : path;
        var templateSegments = template.Split('/');
        var pathSegments = relative.Split('?')[0].Split('/');
        if (templateSegments.Length != pathSegments.Length) return false;
        return templateSegments.Zip(pathSegments).All(pair =>
            pair.First.StartsWith('{') ? pair.Second.Length > 0 : pair.First == pair.Second);
    }
}
