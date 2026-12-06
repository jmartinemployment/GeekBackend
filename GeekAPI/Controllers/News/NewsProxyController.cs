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
/// </remarks>
[ApiController]
[RequireApiKey]
[Route("api/news")]
public sealed class NewsProxyController(IHttpClientFactory httpClientFactory) : ControllerBase
{
    /// <summary>The one caller whose key opens this proxy. Its key is GEEK_API_KEY_GEEK_NEWS_AGGREGATOR.</summary>
    public const string Caller = "geek-news-aggregator";

    [HttpPost("feeds")]
    public Task AddFeed(CancellationToken ct) => Forward(HttpMethod.Post, "feeds", ct);

    [HttpGet("feeds/enabled")]
    public Task EnabledFeeds(CancellationToken ct) => Forward(HttpMethod.Get, "feeds/enabled", ct);

    [HttpPost("runs")]
    public Task StartRun(CancellationToken ct) => Forward(HttpMethod.Post, "runs", ct);

    [HttpPost("runs/{id:guid}/complete")]
    public Task CompleteRun(Guid id, CancellationToken ct) => Forward(HttpMethod.Post, $"runs/{id:D}/complete", ct);

    [HttpPost("runs/{id:guid}/fail")]
    public Task FailRun(Guid id, CancellationToken ct) => Forward(HttpMethod.Post, $"runs/{id:D}/fail", ct);

    [HttpPost("runs/{id:guid}/feeds")]
    public Task RecordFeedResult(Guid id, CancellationToken ct) => Forward(HttpMethod.Post, $"runs/{id:D}/feeds", ct);

    [HttpPost("articles")]
    public Task AddArticle(CancellationToken ct) => Forward(HttpMethod.Post, "articles", ct);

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

    /// <summary>Sends the request to repo/news/{repoPath} and copies GeekRepository's answer back, status, headers and body.</summary>
    private async Task Forward(HttpMethod method, string repoPath, CancellationToken ct)
    {
        if (HttpContext.Items[ApiCallerKeys.CallerItem] as string != Caller)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            await Response.WriteAsJsonAsync(new { error = "Only the news aggregator's key opens these routes.", code = "forbidden" }, ct);
            return;
        }

        var http = httpClientFactory.CreateClient("GeekRepository");
        using var request = new HttpRequestMessage(method, new Uri(http.BaseAddress!, $"repo/news/{repoPath}"));

        if (Request.ContentLength is > 0 || Request.ContentType is not null)
        {
            request.Content = new StreamContent(Request.Body);
            if (Request.ContentType is not null)
                request.Content.Headers.TryAddWithoutValidation("Content-Type", Request.ContentType);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        Response.StatusCode = (int)response.StatusCode;
        foreach (var header in response.Headers)
            Response.Headers[header.Key] = header.Value.ToArray();
        foreach (var header in response.Content.Headers)
            Response.Headers[header.Key] = header.Value.ToArray();
        Response.Headers.Remove("transfer-encoding");

        await response.Content.CopyToAsync(Response.Body, ct);
    }
}
