using GeekAPI.Auth;
using GeekAPI.Controllers.Video.Hubs;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.Video;
using GeekApplication.Models.Video;
using GeekApplication.Results;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Video;

/// <summary>
/// Render worker protocol endpoints (<c>/api/geek-video/worker/*</c>).
/// Requires a valid <c>X-API-Key</c> via <see cref="RequireApiKeyAttribute"/> whose verified caller is
/// strictly <c>geek-video-worker</c> (refusing user JWTs with 401 and all other API callers with 403).
/// </summary>
[ApiController]
[RequireApiKey]
[Route("api/geek-video/worker")]
public sealed class VideoWorkerController(VideoRenderJobService renderJobs) : ControllerBase
{
    public sealed record WorkerClaimRequest(string? WorkerId, int? LeaseSeconds = null);

    public sealed record WorkerHeartbeatRequest(
        string? WorkerId,
        int? ProgressPct = null,
        string? Phase = null,
        string? Status = null,
        int? ExtendSeconds = null);

    public sealed record WorkerUploadTokenRequest(
        string? WorkerId,
        string? ContentType,
        string? Filename,
        long? MaxBytes = null);

    public sealed record WorkerCompleteRequest(
        string? WorkerId,
        Guid? OutputMediaId = null,
        Guid? ThumbnailMediaId = null,
        int? DurationMs = null,
        string? LocalProjectPath = null);

    public sealed record WorkerFailRequest(string? WorkerId, string? ErrorMessage);

    public sealed record WorkerMediaFetchUrlRequest(string? WorkerId, Guid WorkspaceId);

    [HttpPost("claim-next")]
    public async Task<IActionResult> ClaimNext([FromBody] WorkerClaimRequest? request, CancellationToken ct)
    {
        if (NotTheVideoWorker() is { } refusal) return refusal;
        if (request is null)
            return Failure("A claim-next payload is required.", VideoFailureCodes.InvalidRequest);

        return Answer(await renderJobs.ClaimNextAsync(request.WorkerId, request.LeaseSeconds, ct));
    }

    [HttpPost("jobs/{jobId:guid}/claim")]
    public async Task<IActionResult> ClaimJob(Guid jobId, [FromBody] WorkerClaimRequest? request, CancellationToken ct)
    {
        if (NotTheVideoWorker() is { } refusal) return refusal;
        if (request is null)
            return Failure("A claim payload is required.", VideoFailureCodes.InvalidRequest);

        return Answer(await renderJobs.ClaimJobAsync(jobId, request.WorkerId, request.LeaseSeconds, ct));
    }

    [HttpPost("jobs/{jobId:guid}/heartbeat")]
    public async Task<IActionResult> Heartbeat(Guid jobId, [FromBody] WorkerHeartbeatRequest? request, CancellationToken ct)
    {
        if (NotTheVideoWorker() is { } refusal) return refusal;
        if (request is null)
            return Failure("A heartbeat payload is required.", VideoFailureCodes.InvalidRequest);

        if (!string.IsNullOrWhiteSpace(request.Status)
            && !string.IsNullOrWhiteSpace(request.Phase)
            && !string.Equals(request.Status.Trim(), request.Phase.Trim(), StringComparison.Ordinal))
        {
            return Failure("status and phase must match when both are provided.", VideoFailureCodes.InvalidRequest);
        }

        var phase = !string.IsNullOrWhiteSpace(request.Status) ? request.Status : request.Phase;
        return Answer(await renderJobs.HeartbeatAsync(
            jobId,
            request.WorkerId,
            request.ProgressPct,
            phase,
            request.ExtendSeconds ?? VideoBrandRules.DefaultLeaseSeconds,
            ct));
    }

    [HttpPost("jobs/{jobId:guid}/upload-token")]
    public async Task<IActionResult> UploadToken(Guid jobId, [FromBody] WorkerUploadTokenRequest? request, CancellationToken ct)
    {
        if (NotTheVideoWorker() is { } refusal) return refusal;
        if (request is null)
            return Failure("An upload-token payload is required.", VideoFailureCodes.InvalidRequest);

        return Answer(await renderJobs.MintUploadTokenAsync(
            jobId,
            request.WorkerId,
            request.ContentType,
            request.Filename,
            request.MaxBytes,
            ct));
    }

    [HttpPost("jobs/{jobId:guid}/complete")]
    public async Task<IActionResult> Complete(Guid jobId, [FromBody] WorkerCompleteRequest? request, CancellationToken ct)
    {
        if (NotTheVideoWorker() is { } refusal) return refusal;
        if (request is null)
            return Failure("A completion payload is required.", VideoFailureCodes.InvalidRequest);

        return Answer(await renderJobs.CompleteJobAsync(
            jobId,
            new CompleteRenderJobCommand(
                request.WorkerId ?? string.Empty,
                request.OutputMediaId,
                request.ThumbnailMediaId,
                request.DurationMs,
                request.LocalProjectPath),
            ct));
    }

    [HttpPost("jobs/{jobId:guid}/fail")]
    public async Task<IActionResult> Fail(Guid jobId, [FromBody] WorkerFailRequest? request, CancellationToken ct)
    {
        if (NotTheVideoWorker() is { } refusal) return refusal;
        if (request is null)
            return Failure("A failure payload is required.", VideoFailureCodes.InvalidRequest);

        return Answer(await renderJobs.FailJobAsync(
            jobId,
            new FailRenderJobCommand(request.WorkerId ?? string.Empty, request.ErrorMessage ?? string.Empty),
            ct));
    }

    [HttpPost("jobs/{jobId:guid}/media/{mediaId:guid}/fetch-url")]
    public async Task<IActionResult> MediaFetchUrl(
        Guid jobId,
        Guid mediaId,
        [FromBody] WorkerMediaFetchUrlRequest? request,
        CancellationToken ct)
    {
        if (NotTheVideoWorker() is { } refusal) return refusal;
        if (request is null)
            return Failure("A media fetch-url payload is required.", VideoFailureCodes.InvalidRequest);

        return Answer(await renderJobs.GetWorkerMediaFetchUrlAsync(
            jobId,
            mediaId,
            request.WorkerId,
            request.WorkspaceId,
            ct));
    }

    private IActionResult? NotTheVideoWorker() =>
        string.Equals(HttpContext.Items[ApiCallerKeys.CallerItem] as string, VideoHub.WorkerCallerName, StringComparison.Ordinal)
            ? null
            : StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = $"Only the {VideoHub.WorkerCallerName} caller key opens this route.",
                code = VideoFailureCodes.Forbidden,
            });

    private IActionResult Answer<T>(Result<T> result) =>
        result.IsSuccess ? Ok(result.Value) : Failure(result.Error, result.ErrorCode);

    private ObjectResult Failure(string? error, string? code) =>
        StatusCode(StoreAnswers.StatusFor(code), new
        {
            error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error,
            code,
        });
}
