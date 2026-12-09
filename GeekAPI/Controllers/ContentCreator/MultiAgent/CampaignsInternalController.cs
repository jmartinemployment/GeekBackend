using GeekAPI.Auth;
using GeekAPI.Controllers.Social;
using GeekAPI.Services.ContentCreator.DailyPosts;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.ContentCreator.MultiAgent;

/// <summary>
/// Test campaigns behind the internal key (ApiKeyMiddleware's <c>/api/{x}/internal/*</c> convention), for the operator's workspace
/// (<see cref="IOperatorWorkspaces"/>), never a browser session. A day is written now and answered when its drafts are saved, or refused
/// naming why; with <c>check</c>, only its grounding is found and said. Every draft waits for Jeff's approval: nothing here approves,
/// schedules or publishes.
/// </summary>
[ApiController]
[Route("api/geek-content-creator/internal/campaigns")]
[StoreFailureIsSaid]
public sealed partial class CampaignsInternalController(
    IOperatorWorkspaces operators,
    CampaignDays days,
    ILogger<CampaignsInternalController> logger) : ControllerBase
{
    [HttpPost("{campaign}/days/{day}")]
    public async Task<IActionResult> WriteDay(string campaign, string day, [FromBody] CampaignDayRequest? request, CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out var date)) return Failure(this, "A day is written as yyyy-MM-dd.", StoreFailureCodes.InvalidRequest);
        if (CampaignDays.Problem(campaign, request) is { } problem) return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        LogAsked(Caller, campaign, date, request!.Tool!, request.Check);
        try
        {
            return Ok(await days.WriteAsync(workspace.Value!, campaign, date, request, ct));
        }
        catch (DailyPostRefusal ex)
        {
            LogRefused(campaign, date, ex.Message);
            return Failure(this, ex.Message, StoreFailureCodes.InvalidRequest);
        }
    }

    /// <summary>
    /// Draws a campaign day's graphics again in the approved layout (one place, or all), keeping each callout, line, caption and orange
    /// line; with a headline, that place's headline is replaced first. Only drafts waiting for approval; they still wait.
    /// </summary>
    [HttpPost("{campaign}/days/{day}/redraw")]
    public async Task<IActionResult> Redraw(string campaign, string day, [FromBody] CampaignRedrawRequest? request, CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out var date)) return Failure(this, "A day is written as yyyy-MM-dd.", StoreFailureCodes.InvalidRequest);
        request ??= new CampaignRedrawRequest();
        if (request.Place is not null && !GeekApplication.Models.ContentCreator.MultiAgent.DailyPostPlaces.All.Contains(request.Place))
            return Failure(this, $"A place is one of {string.Join(", ", GeekApplication.Models.ContentCreator.MultiAgent.DailyPostPlaces.All)}.", StoreFailureCodes.InvalidRequest);

        LogRedraw(Caller, campaign, date, request.Place ?? "every place", request.Headline is not null);
        try
        {
            var redrawn = await days.RedrawAsync(workspace.Value!, campaign, date, request, ct);
            return Ok(redrawn.Select(pair => new
            {
                draftId = pair.After.Id,
                platform = pair.After.Platform,
                variant = pair.After.Variant,
                oldHeadline = pair.Before.Title,
                oldAddress = pair.Before.Graphic is { } before && before.TryGetProperty("address", out var was) ? was.GetString() : null,
                address = pair.After.Graphic is { } after && after.TryGetProperty("address", out var now) ? now.GetString() : null,
                headline = pair.After.Title,
                oldCallout = pair.Before.Callout,
                callout = pair.After.Callout,
                captionChanged = pair.Before.BodyText != pair.After.BodyText,
                checkedOnly = request.Check,
                oldMediaId = pair.Before.MediaId,
                newMediaId = pair.After.MediaId,
                reviewState = pair.After.ReviewState,
            }).ToList());
        }
        catch (DailyPostRefusal ex)
        {
            return Failure(this, ex.Message, StoreFailureCodes.InvalidRequest);
        }
    }

    private string Caller => HttpContext.Items[ApiCallerKeys.CallerItem] as string ?? "unknown";

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} asked campaign {Campaign} to draw {Day} again ({Place}), new headline: {Headline}.")]
    private partial void LogRedraw(string caller, string campaign, DateOnly day, string place, bool headline);

    [LoggerMessage(Level = LogLevel.Information, Message = "Internal caller {Caller} asked campaign {Campaign} to write {Day} ({Tool}), check only: {Check}.")]
    private partial void LogAsked(string caller, string campaign, DateOnly day, string tool, bool check);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Campaign {Campaign}: {Day} was refused: {Reason}")]
    private partial void LogRefused(string campaign, DateOnly day, string reason);
}

/// <summary>
/// The operator's published posts' engagement behind the internal key: read back now from Facebook and Instagram (POST pull, asked for
/// and done, never on a timer), and the newest counts read, with each post's campaign, variant and callout (GET).
/// </summary>
[ApiController]
[Route("api/geek-content-creator/internal/post-metrics")]
[StoreFailureIsSaid]
public sealed class PostMetricsInternalController(
    IOperatorWorkspaces operators, GeekAPI.Services.Publishing.Metrics.PostMetricsPull pull, GeekApplication.Interfaces.Publishing.IPostMetricsStore metrics)
    : ControllerBase
{
    [HttpPost("pull")]
    public async Task<IActionResult> Pull(CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        return Ok(await pull.PullAsync(workspace.Value!.Id, ct));
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? campaign, CancellationToken ct)
    {
        var workspace = await operators.GetOperatorAsync(ct);
        if (!workspace.IsSuccess) return Failure(this, workspace.Error, workspace.ErrorCode);
        return Answer(this, await metrics.ListAsync(workspace.Value!.Id, campaign, ct));
    }
}
