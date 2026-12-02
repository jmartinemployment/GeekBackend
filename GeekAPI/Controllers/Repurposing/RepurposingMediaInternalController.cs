using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Media;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Repurposing;

/// <summary>
/// The media server's calls into GeekAPI (api/repurposing/internal/*). ApiKeyMiddleware authenticates every X-API-Key on an internal
/// path, and a caller's key opens every such route, so each route here checks that the caller is the media server's own
/// (<see cref="RepurposingMediaSettings.Caller"/>) and refuses any other with 403: the RAG library's key, on the same VPS, does not open
/// them. A store that cannot answer is said (503), never read as "not referenced", so the server's sweep deletes nothing then, and a
/// report the server should send again (503) is told apart from one it should not (400, 404, 409), which it sets aside.
/// </summary>
[ApiController]
[Route("api/repurposing/internal")]
public sealed class RepurposingMediaInternalController(
    IRepurposingTenantStore tenants,
    IRepurposeWorkflowStore workflows,
    IRepurposeProgressNotifier notifier,
    RepurposeWorkQueue queue,
    ILogger<RepurposingMediaInternalController> logger) : ControllerBase
{
    /// <summary>
    /// What the media server reports: a stored upload (<see cref="MediaStoredEvent"/>), or how a transcription it was given is going
    /// (<see cref="TranscriptionEvent"/>, with <see cref="State"/> one of <see cref="TranscriptionStates"/>).
    /// </summary>
    public sealed record MediaEvent(
        string? Type,
        Guid? TenantId,
        Guid? MediaId = null,
        Guid? WorkflowId = null,
        Guid? StepLogId = null,
        string? State = null,
        JsonElement? Segments = null,
        string? Language = null,
        long? MediaDurationMs = null,
        int? DurationMs = null,
        string? Error = null);

    /// <summary>An upload finished and is on disk under its tenant.</summary>
    public const string MediaStoredEvent = "media_stored";

    /// <summary>A transcription the worker handed to the server: waiting for the work-mode lock, started, completed or failed.</summary>
    public const string TranscriptionEvent = "transcription";

    public static class TranscriptionStates
    {
        public const string Waiting = "waiting_for_vps";
        public const string Started = "started";
        public const string Completed = "completed";
        public const string Failed = "failed";
    }

    /// <summary>The most segments and text one transcript may carry into a step log.</summary>
    public const int MaxSegments = 20_000;
    public const int MaxTranscriptCharacters = 2_000_000;
    public const int MaxErrorCharacters = 2_000;

    [HttpPost("media-events")]
    public async Task<IActionResult> MediaEvents([FromBody] MediaEvent? report, CancellationToken ct)
    {
        if (NotTheMediaServer() is { } refusal) return refusal;
        if (report is null) return Invalid("A report is required.");
        if (report.TenantId is not { } tenantId || tenantId == Guid.Empty) return Invalid("A report names its tenant.");

        switch (report.Type)
        {
            case MediaStoredEvent:
            {
                if (report.MediaId is not { } mediaId || mediaId == Guid.Empty) return Invalid("A stored file names its id.");

                var tenant = await tenants.GetAsync(tenantId, ct);
                if (!tenant.IsSuccess) return Refuse(RepurposingController.StatusFor(tenant.ErrorCode), tenant.Error ?? "The tenant could not be read.", tenant.ErrorCode);

                await notifier.MediaStoredAsync(tenantId, mediaId, ct);
                return Accepted();
            }
            case TranscriptionEvent:
                return await TranscriptionAsync(tenantId, report, ct);
            default:
                return Invalid($"\"{report.Type}\" is not a report GeekAPI takes.");
        }
    }

    private async Task<IActionResult> TranscriptionAsync(Guid tenantId, MediaEvent report, CancellationToken ct)
    {
        const string step = RepurposeWorkflowSteps.VpsTranscription;
        if (report.WorkflowId is not { } workflowId || workflowId == Guid.Empty) return Invalid("A transcription report names its run.");
        if (report.StepLogId is not { } stepLogId || stepLogId == Guid.Empty) return Invalid("A transcription report names its step's log.");

        switch (report.State)
        {
            case TranscriptionStates.Waiting:
            case TranscriptionStates.Started:
                // Nothing is written: the workflow stays waiting. The screen hears the run moved, and reads its state.
                await notifier.WorkflowProgressAsync(tenantId, workflowId, RepurposeWorkflowStatuses.WaitingForVps, step, null, ct);
                return Accepted();

            case TranscriptionStates.Completed:
            {
                if (TranscriptProblem(report.Segments) is { } problem) return Invalid(problem);
                if (report.DurationMs is < 0) return Invalid("A duration cannot be negative.");
                var output = JsonSerializer.SerializeToElement(new
                {
                    segments = report.Segments!.Value,
                    language = report.Language,
                    mediaDurationMs = report.MediaDurationMs,
                });
                var resumed = await workflows.ResumeAfterVpsAsync(tenantId, workflowId,
                    new ResumeAfterVpsCommand(step, RepurposeWorkflowSteps.IngestionAgent, stepLogId, output, report.DurationMs, null), ct);
                if (!resumed.IsSuccess) return Unwritten(workflowId, resumed.Error, resumed.ErrorCode);

                if (!queue.Wake(workflowId))
                    logger.LogError("Workflow {WorkflowId} was queued after its transcription but the worker could not be woken (shutting down); the next start claims it.", workflowId);
                await notifier.WorkflowProgressAsync(tenantId, workflowId, resumed.Value!.Status, resumed.Value.CurrentStep, null, ct);
                return Accepted();
            }

            case TranscriptionStates.Failed:
            {
                if (string.IsNullOrWhiteSpace(report.Error)) return Invalid("A failure says what failed.");
                var reason = report.Error.Trim();
                if (reason.Length > MaxErrorCharacters) reason = reason[..MaxErrorCharacters];
                var failed = await workflows.FailAfterVpsAsync(tenantId, workflowId,
                    new FailAfterVpsCommand(step, stepLogId, $"The media server could not transcribe the upload: {reason}"), ct);
                if (!failed.IsSuccess) return Unwritten(workflowId, failed.Error, failed.ErrorCode);

                await notifier.WorkflowProgressAsync(tenantId, workflowId, RepurposeWorkflowStatuses.Failed, step, null, ct);
                return Accepted();
            }

            default:
                return Invalid($"\"{report.State}\" is not a transcription state.");
        }
    }

    /// <summary>Why the segments are not a transcript, or null when they are: in order, each with its times and some text, within the limits.</summary>
    internal static string? TranscriptProblem(JsonElement? segments)
    {
        if (segments is not { ValueKind: JsonValueKind.Array } array) return "A transcription that completed carries its segments.";
        if (array.GetArrayLength() > MaxSegments) return $"A transcript has at most {MaxSegments} segments.";
        long previousStart = 0;
        long characters = 0;
        var index = 0;
        foreach (var segment in array.EnumerateArray())
        {
            if (segment.ValueKind != JsonValueKind.Object
                || !segment.TryGetProperty("startMs", out var start) || !start.TryGetInt64(out var startMs) || startMs < previousStart
                || !segment.TryGetProperty("endMs", out var end) || !end.TryGetInt64(out var endMs) || endMs <= startMs
                || !segment.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(text.GetString()))
            {
                return $"Segment {index} is not one: its times in order and some text.";
            }

            characters += text.GetString()!.Length;
            previousStart = startMs;
            index++;
        }

        return characters > MaxTranscriptCharacters ? $"A transcript carries at most {MaxTranscriptCharacters} characters." : null;
    }

    [HttpGet("media/{tenantId:guid}/{mediaId:guid}/referenced")]
    public async Task<IActionResult> Referenced(Guid tenantId, Guid mediaId, CancellationToken ct)
    {
        if (NotTheMediaServer() is { } refusal) return refusal;
        var reference = await workflows.IsMediaReferencedAsync(tenantId, mediaId, ct);
        return reference.IsSuccess
            ? Ok(new { referenced = reference.Value!.Referenced })
            : Refuse(RepurposingController.StatusFor(reference.ErrorCode), reference.Error ?? "Whether the file is used could not be read.", reference.ErrorCode);
    }

    /// <summary>A report that could not be written: one the store refused is said with its code; the server sets it aside unless it is 503.</summary>
    private ObjectResult Unwritten(Guid workflowId, string? error, string? code)
    {
        logger.LogError("A media server report for workflow {WorkflowId} was not written ({Code}): {Error}", workflowId, code, error);
        return Refuse(RepurposingController.StatusFor(code), error ?? "The report could not be written.", code);
    }

    private IActionResult? NotTheMediaServer() =>
        HttpContext.Items[ApiCallerKeys.CallerItem] as string == RepurposingMediaSettings.Caller
            ? null
            : Refuse(StatusCodes.Status403Forbidden, "Only the media server's key opens these routes.", RepurposingFailureCodes.Forbidden);

    private ObjectResult Invalid(string error) => Refuse(StatusCodes.Status400BadRequest, error, RepurposingFailureCodes.InvalidRequest);

    private ObjectResult Refuse(int status, string error, string? code) => StatusCode(status, new { error, code });
}
