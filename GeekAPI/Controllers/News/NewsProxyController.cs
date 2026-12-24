using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GeekAPI.Auth;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.News;

/// <summary>
/// The news aggregator's store, forwarded to GeekRepository's repo/news/* with GeekAPI's own token. GeekAPI holds no
/// database and no news rows: each route here is one GeekRepository route and nothing else is reachable through it.
/// </summary>
/// <remarks>
/// The caller is geek-news-aggregator, with its own X-API-Key. <see cref="RequireApiKeyAttribute"/> refuses a GeekOAuth
/// token here, and the caller's name is checked on top of the key: another caller's key does not open the store, which is
/// the aggregator's alone. Every route is spelled out, not a catch-all, so a path cannot be steered to a different
/// GeekRepository route (repo/gtm, repo/crm and the rest) through this one.
/// The batch queue has two callers. The aggregator queues a batch; geek-crawler-news claims one and finishes it. Each route
/// checks its own caller, on top of the key.
/// </remarks>
[ApiController]
[RequireApiKey]
[Route("api/news")]
public sealed class NewsProxyController(IHttpClientFactory httpClientFactory) : ControllerBase
{
    /// <summary>The one caller whose key opens this proxy. Its key is GEEK_API_KEY_GEEK_NEWS_AGGREGATOR.</summary>
    public const string Caller = "geek-news-aggregator";

    /// <summary>The crawl machine's caller, whose key claims and finishes a queued batch. Its key is GEEK_API_KEY_GEEK_CRAWLER_NEWS.</summary>
    public const string CrawlerCaller = "geek-crawler-news";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [HttpPost("feeds")]
    public Task AddFeed(CancellationToken ct) => Forward(HttpMethod.Post, "feeds", ct);

    [HttpGet("feeds/enabled")]
    public Task EnabledFeeds(CancellationToken ct) => Forward(HttpMethod.Get, "feeds/enabled", ct);

    [HttpPost("runs")]
    public Task StartRun(CancellationToken ct) => Forward(HttpMethod.Post, "runs", ct);

    [HttpGet("runs/{id:guid}")]
    public Task GetRun(Guid id, CancellationToken ct) => Forward(HttpMethod.Get, $"runs/{id:D}", ct);

    [HttpPost("runs/{id:guid}/complete")]
    public Task CompleteRun(Guid id, CancellationToken ct) => Forward(HttpMethod.Post, $"runs/{id:D}/complete", ct);

    [HttpPost("runs/{id:guid}/fail")]
    public Task FailRun(Guid id, CancellationToken ct) => Forward(HttpMethod.Post, $"runs/{id:D}/fail", ct);

    [HttpPost("runs/{id:guid}/feeds")]
    public Task RecordFeedResult(Guid id, CancellationToken ct) => Forward(HttpMethod.Post, $"runs/{id:D}/feeds", ct);

    [HttpPost("articles")]
    public Task AddArticle(CancellationToken ct) => Forward(HttpMethod.Post, "articles", ct);

    [HttpPost("articles/filter-unseen")]
    public Task FilterUnseen(CancellationToken ct) => Forward(HttpMethod.Post, "articles/filter-unseen", ct);

    [HttpGet("items/recent")]
    public Task RecentItems([FromQuery] int hours = 72, CancellationToken ct = default) =>
        Forward(HttpMethod.Get, $"items/recent?hours={hours}", ct);

    [HttpPost("v2/runs/{id:guid}/feeds")]
    public Task RecordV2FeedResult(Guid id, CancellationToken ct) =>
        Forward(HttpMethod.Post, $"v2/runs/{id:D}/feeds", ct);

    [HttpPost("v2/items")]
    public Task SaveV2Items(CancellationToken ct) => Forward(HttpMethod.Post, "v2/items", ct);

    [HttpPost("v2/items/filter-unseen")]
    public Task FilterUnseenV2Items(CancellationToken ct) => Forward(HttpMethod.Post, "v2/items/filter-unseen", ct);

    [HttpGet("v2/items/recent")]
    public Task RecentV2Items([FromQuery] int hours = 72, CancellationToken ct = default) =>
        Forward(HttpMethod.Get, $"v2/items/recent?hours={hours}", ct);

    [HttpPost("clusters")]
    public Task SaveClusters(CancellationToken ct) => Forward(HttpMethod.Post, "clusters", ct);

    [HttpGet("clusters")]
    public Task GetClusters([FromQuery(Name = "run_id")] string? runId, CancellationToken ct) =>
        Forward(
            HttpMethod.Get,
            string.IsNullOrWhiteSpace(runId) ? "clusters" : $"clusters?run_id={Uri.EscapeDataString(runId)}",
            ct);

    [HttpPost("scores")]
    public Task SaveScores(CancellationToken ct) => Forward(HttpMethod.Post, "scores", ct);

    [HttpGet("scores")]
    public Task GetScores([FromQuery(Name = "run_id")] string? runId, CancellationToken ct) =>
        Forward(
            HttpMethod.Get,
            string.IsNullOrWhiteSpace(runId) ? "scores" : $"scores?run_id={Uri.EscapeDataString(runId)}",
            ct);

    [HttpPost("editions")]
    public Task SaveEdition(CancellationToken ct) => Forward(HttpMethod.Post, "editions", ct);

    [HttpGet("editions/recent")]
    public Task RecentEditions([FromQuery] int limit = 7, CancellationToken ct = default) =>
        Forward(HttpMethod.Get, $"editions/recent?limit={limit}", ct);

    [HttpGet("editions/latest")]
    public Task LatestEdition(CancellationToken ct) => Forward(HttpMethod.Get, "editions/latest", ct);

    [HttpPost("articles/{id:guid}/resolved-url")]
    public Task ClaimResolvedUrl(Guid id, CancellationToken ct) => Forward(HttpMethod.Post, $"articles/{id:D}/resolved-url", ct);

    [HttpPost("articles/{id:guid}/skipped")]
    public Task MarkSkipped(Guid id, CancellationToken ct) => Forward(HttpMethod.Post, $"articles/{id:D}/skipped", ct);

    [HttpPost("articles/{id:guid}/verified")]
    public Task MarkVerified(Guid id, CancellationToken ct) => Forward(HttpMethod.Post, $"articles/{id:D}/verified", ct);

    [HttpGet("runs/{id:guid}/verified")]
    public Task VerifiedForRun(Guid id, CancellationToken ct) => Forward(HttpMethod.Get, $"runs/{id:D}/verified", ct);

    [HttpGet("verified")]
    public Task VerifiedSince([FromQuery] string? topic, [FromQuery] string? since, CancellationToken ct) =>
        Forward(
            HttpMethod.Get,
            $"verified?topic={Uri.EscapeDataString(topic ?? string.Empty)}&since={Uri.EscapeDataString(since ?? string.Empty)}",
            ct);

    [HttpPost("deliveries")]
    public Task RecordDeliveries(CancellationToken ct) => Forward(HttpMethod.Post, "deliveries", ct);

    /// <summary>
    /// Queues the aggregator's batch in GeekRepository, unchanged, and answers the aggregator's contract: 202, with each
    /// article under accepted, or under duplicates when the collection run and topic were already queued. Each article's
    /// runId is the batch's id in the queue, since no crawl run exists until the batch is claimed. newsBatchId is the
    /// collection run, as the aggregator sent it.
    /// </summary>
    [HttpPost("batches")]
    public async Task QueueBatch(CancellationToken ct)
    {
        if (!await AdmittedAsync(Caller, ct)) return;

        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        var body = buffer.ToArray();

        var intake = ReadIntake(body);
        if (intake is null)
        {
            await WriteErrorAsync(
                StatusCodes.Status400BadRequest,
                "A batch needs its collectionRunId, and each of its articles an aggregatorArticleId.",
                "invalid_request",
                ct);
            return;
        }

        var http = httpClientFactory.CreateClient("GeekRepository");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(http.BaseAddress!, "repo/news/batches"))
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            // A refusal of the whole batch, or GeekRepository's own failure, is the aggregator's to read as it is.
            await Relay(response, ct);
            return;
        }

        var queued = await response.Content.ReadFromJsonAsync<NewsBatchQueuedAnswer>(Json, ct)
            ?? throw new InvalidOperationException("GeekRepository answered a queued batch without its batch id.");

        var runId = queued.BatchId.ToString("D");
        var articles = intake.Articles!
            .Select(a => new NewsBatchArticleAnswer { AggregatorArticleId = a.AggregatorArticleId!, RunId = runId })
            .ToList();

        Response.StatusCode = StatusCodes.Status202Accepted;
        await Response.WriteAsJsonAsync(new NewsBatchAcceptedResponse
        {
            NewsBatchId = intake.CollectionRunId,
            Accepted = queued.Accepted ? articles : new List<NewsBatchArticleAnswer>(),
            Duplicates = queued.Accepted ? new List<NewsBatchArticleAnswer>() : articles,
        }, Json, ct);
    }

    [HttpPost("batches/claim")]
    public Task ClaimBatch(CancellationToken ct) => Forward(HttpMethod.Post, "batches/claim", CrawlerCaller, ct);

    [HttpPost("batches/{id:guid}/finish")]
    public Task FinishBatch(Guid id, CancellationToken ct) => Forward(HttpMethod.Post, $"batches/{id:D}/finish", CrawlerCaller, ct);

    /// <summary>Sends the request to repo/news/{repoPath} for the aggregator's key, and copies GeekRepository's answer back.</summary>
    private Task Forward(HttpMethod method, string repoPath, CancellationToken ct) => Forward(method, repoPath, Caller, ct);

    /// <summary>Sends the request to repo/news/{repoPath} for the one caller allowed that route, and copies GeekRepository's answer back.</summary>
    private async Task Forward(HttpMethod method, string repoPath, string allowedCaller, CancellationToken ct)
    {
        if (!await AdmittedAsync(allowedCaller, ct)) return;

        var http = httpClientFactory.CreateClient("GeekRepository");
        using var request = new HttpRequestMessage(method, new Uri(http.BaseAddress!, $"repo/news/{repoPath}"));

        if (Request.ContentLength is > 0 || Request.ContentType is not null)
        {
            request.Content = new StreamContent(Request.Body);
            if (Request.ContentType is not null)
                request.Content.Headers.TryAddWithoutValidation("Content-Type", Request.ContentType);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await Relay(response, ct);
    }

    /// <summary>Whether the request came in on the key of the one caller this route admits. Otherwise it is answered 403 here.</summary>
    private async Task<bool> AdmittedAsync(string allowedCaller, CancellationToken ct)
    {
        if ((HttpContext.Items[ApiCallerKeys.CallerItem] as string) == allowedCaller) return true;

        await WriteErrorAsync(StatusCodes.Status403Forbidden, $"Only the key of {allowedCaller} opens this route.", "forbidden", ct);
        return false;
    }

    /// <summary>The batch's collection run and article ids, or null when the body does not name them. The rest of the batch is GeekRepository's to check.</summary>
    private static NewsBatchIntake? ReadIntake(byte[] body)
    {
        NewsBatchIntake? intake;
        try
        {
            intake = JsonSerializer.Deserialize<NewsBatchIntake>(body, Json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (intake is null || intake.CollectionRunId == Guid.Empty) return null;
        if (intake.Articles is not { Count: > 0 } articles) return null;
        return articles.Any(a => string.IsNullOrWhiteSpace(a.AggregatorArticleId)) ? null : intake;
    }

    private async Task WriteErrorAsync(int status, string error, string code, CancellationToken ct)
    {
        Response.StatusCode = status;
        await Response.WriteAsJsonAsync(new { error, code }, ct);
    }

    /// <summary>Copies GeekRepository's answer back to the caller: status, headers and body.</summary>
    private async Task Relay(HttpResponseMessage response, CancellationToken ct)
    {
        Response.StatusCode = (int)response.StatusCode;
        foreach (var header in response.Headers)
            Response.Headers[header.Key] = header.Value.ToArray();
        foreach (var header in response.Content.Headers)
            Response.Headers[header.Key] = header.Value.ToArray();
        Response.Headers.Remove("transfer-encoding");

        await response.Content.CopyToAsync(Response.Body, ct);
    }
}

/// <summary>The part of a queued batch the proxy reads to answer. The batch itself goes to GeekRepository unchanged.</summary>
public sealed class NewsBatchIntake
{
    public Guid CollectionRunId { get; set; }
    public List<NewsBatchIntakeArticle>? Articles { get; set; }
}

/// <summary>One article of a queued batch, as far as the proxy reads it.</summary>
public sealed class NewsBatchIntakeArticle
{
    public string? AggregatorArticleId { get; set; }
}

/// <summary>GeekRepository's answer to POST repo/news/batches.</summary>
public sealed class NewsBatchQueuedAnswer
{
    public Guid BatchId { get; set; }
    public bool Accepted { get; set; }
}

/// <summary>202 of POST api/news/batches: the answer the aggregator's consumer reads, under accepted, duplicates and rejected.</summary>
public sealed class NewsBatchAcceptedResponse
{
    public Guid NewsBatchId { get; set; }
    public List<NewsBatchArticleAnswer> Accepted { get; set; } = [];
    public List<NewsBatchArticleAnswer> Duplicates { get; set; } = [];
    public List<NewsBatchRejection> Rejected { get; set; } = [];
}

/// <summary>An article named under accepted or duplicates, with the run it is queued under.</summary>
public sealed class NewsBatchArticleAnswer
{
    public string AggregatorArticleId { get; set; } = "";
    public string RunId { get; set; } = "";
}

/// <summary>An article named under rejected. The queue refuses a whole batch rather than one article, so this stays empty.</summary>
public sealed class NewsBatchRejection
{
    public string AggregatorArticleId { get; set; } = "";
    public string Reason { get; set; } = "";
}
