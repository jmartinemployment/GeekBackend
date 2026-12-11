using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.HttpClients;
using GeekAPI.Services.GeekCrawler;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Controllers.GeekCrawler.Hubs;

/// <summary>
/// Realtime channel for Geek-Crawler runs at <c>/hubs/geek-crawler-realtime</c>.
/// Supports authenticated user sessions (JWT Bearer) for run progress and <c>CrawlDiffComputed</c>,
/// and authenticated external Geek-Crawler-v2 workers (<c>X-API-Key</c>) for <c>WakeCrawlSchedule</c>.
/// </summary>
[Authorize(AuthenticationSchemes = $"{JwtBearerDefaults.AuthenticationScheme},{CrawlerApiKeyAuthHandler.SchemeName}")]
public sealed class GeekCrawlerRealtimeHub : Hub
{
    public const string ScheduleWakeGroup = "geek-crawler:schedule-wake";

    private readonly HttpGeekCrawlerRepository _repo;
    private readonly ILogger<GeekCrawlerRealtimeHub> _logger;

    public GeekCrawlerRealtimeHub(HttpGeekCrawlerRepository repo, ILogger<GeekCrawlerRealtimeHub> logger)
    {
        _repo = repo;
        _logger = logger;
    }

    public static string RunGroup(Guid runId) => $"geek-crawler:{runId:D}";

    public async Task JoinGeekCrawlerRun(Guid runId)
    {
        var userId = Context.User?.FindFirst("sub")?.Value
            ?? Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(userId))
            throw new HubException("Unauthorized");

        var run = await _repo.GetRunAsync(runId, Context.ConnectionAborted);
        if (run is null)
            throw new HubException("Crawl run not found");

        if (!string.Equals(run.OwnerUserId, userId, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("User {UserId} denied JoinGeekCrawlerRun for {RunId}.", userId, runId);
            throw new HubException("Forbidden");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, RunGroup(runId));
        await Clients.Caller.SendAsync(
            "GeekCrawlerEvent",
            GeekCrawlerEventMapper.MapRun(run),
            Context.ConnectionAborted);
    }

    public Task LeaveGeekCrawlerRun(Guid runId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, RunGroup(runId));

    /// <summary>
    /// Joins the server-pushed schedule wake channel (<c>WakeCrawlSchedule</c>).
    /// Restricted strictly to external Geek-Crawler-v2 processes authenticated with <c>GEEK_BACKEND_API_KEY</c>.
    /// </summary>
    public async Task JoinScheduleWake()
    {
        var caller = Context.User?.FindFirst(CrawlerApiKeyAuthHandler.CallerClaimType)?.Value;
        if (!string.Equals(caller, CrawlerApiKeyAuthHandler.CrawlerServiceCaller, StringComparison.Ordinal))
        {
            _logger.LogWarning("Non-crawler caller denied JoinScheduleWake on connection {ConnectionId}.", Context.ConnectionId);
            throw new HubException("Forbidden");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, ScheduleWakeGroup, Context.ConnectionAborted);
    }

    public Task LeaveScheduleWake() =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, ScheduleWakeGroup, Context.ConnectionAborted);
}
