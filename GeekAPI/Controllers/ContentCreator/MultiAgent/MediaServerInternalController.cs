using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.ContentCreator.MultiAgent;

/// <summary>
/// The media server's calls into GeekAPI (api/geek-content-creator/internal/*). ApiKeyMiddleware authenticates every X-API-Key on an
/// internal path, and a caller's key opens every such route, so each route here checks that the caller is the media server's own
/// (<see cref="RepurposingMediaSettings.Caller"/>) and refuses any other with 403: the RAG library's key, on the same VPS, does not open
/// them. A report the server should send again (503) is told apart from one it should not (400, 404, 409), which it sets aside. The
/// server never deletes media by itself, so it asks GeekAPI nothing about a file's use; GeekAPI deletes a staged file by the staging
/// rule (<see cref="IMediaStaging"/>), run here when a run fails, or by a person's delete.
/// </summary>
[ApiController]
[Route("api/geek-content-creator/internal")]
public sealed class MediaServerInternalController(
    IStagedMediaStore staged,
    IAgentRunStore runs,
    IAgentRunNotifier notifier,
    RepurposeWorkQueue queue,
    IVpsMediaClient media,
    IMediaStaging staging,
    ILogger<MediaServerInternalController> logger) : ControllerBase
{
    /// <summary>
    /// What the media server reports: a stored upload (<see cref="MediaStoredEvent"/>), or how a job it was given is going: a
    /// transcription (<see cref="TranscriptionEvent"/>) or the cutting of a run's Shorts (<see cref="SliceEvent"/>), with
    /// <see cref="State"/> one of <see cref="TranscriptionStates"/>.
    /// </summary>
    public sealed record MediaEvent(
        string? Type,
        Guid? WorkspaceId,
        Guid? MediaId = null,
        Guid? RunId = null,
        Guid? StepLogId = null,
        string? State = null,
        JsonElement? Segments = null,
        string? Language = null,
        long? MediaDurationMs = null,
        int? DurationMs = null,
        string? Error = null,
        IReadOnlyList<Guid>? DerivedMediaIds = null);

    /// <summary>
    /// An upload finished and is on disk under its workspace. A person's file, recorded as its token was issued, is marked stored. A file
    /// GeekAPI uploaded itself (a carousel's PDF) is accepted and changes nothing: GeekAPI marks it stored in the write that has its draft
    /// name it, so a report that arrives first, or after, never makes it a file the app may save.
    /// </summary>
    public const string MediaStoredEvent = "media_stored";

    /// <summary>A transcription the worker handed to the server: waiting for the work-mode lock, started, completed or failed.</summary>
    public const string TranscriptionEvent = "transcription";

    /// <summary>The Shorts the worker handed to the server to cut: waiting, started, completed with the clips' ids in order, or failed.</summary>
    public const string SliceEvent = "slice";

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
        if (report.WorkspaceId is not { } workspaceId || workspaceId == Guid.Empty) return Invalid("A report names its workspace.");

        switch (report.Type)
        {
            case MediaStoredEvent:
            {
                if (report.MediaId is not { } mediaId || mediaId == Guid.Empty) return Invalid("A stored file names its id.");

                // A file with no record (no token GeekAPI issued for it in this workspace) is 404, and the server sets the report aside.
                // The store marks only a person's file stored; one GeekAPI drew comes back as it was, and nobody is told anything.
                var stored = await staged.MarkStoredAsync(workspaceId, mediaId, ct);
                if (!stored.IsSuccess)
                {
                    logger.LogError("A media_stored report for file {MediaId} of workspace {WorkspaceId} was not written ({Code}): {Error}",
                        mediaId, workspaceId, stored.ErrorCode, stored.Error);
                    return Refuse(StoreAnswers.StatusFor(stored.ErrorCode), stored.Error ?? "The file's record could not be written.", stored.ErrorCode);
                }

                if (stored.Value!.Origin == MediaOrigins.Person) await notifier.MediaStoredAsync(workspaceId, mediaId, ct);
                return Accepted();
            }
            case TranscriptionEvent:
                return await TranscriptionAsync(workspaceId, report, ct);
            case SliceEvent:
                return await SliceAsync(workspaceId, report, ct);
            default:
                return Invalid($"\"{report.Type}\" is not a report GeekAPI takes.");
        }
    }

    private async Task<IActionResult> TranscriptionAsync(Guid workspaceId, MediaEvent report, CancellationToken ct)
    {
        const string step = AgentRunSteps.VpsTranscription;
        if (report.RunId is not { } runId || runId == Guid.Empty) return Invalid("A transcription report names its run.");
        if (report.StepLogId is not { } stepLogId || stepLogId == Guid.Empty) return Invalid("A transcription report names its step's log.");

        switch (report.State)
        {
            case TranscriptionStates.Waiting:
            case TranscriptionStates.Started:
                // Nothing is written: the run stays waiting. The screen hears the run moved, and reads its state.
                await notifier.RunProgressAsync(workspaceId, runId, AgentRunStatuses.WaitingForVps, step, null, ct);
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
                var resumed = await runs.ResumeAfterVpsAsync(workspaceId, runId,
                    new ResumeAfterVpsCommand(step, AgentRunSteps.IngestionAgent, stepLogId, output, report.DurationMs, null), ct);
                if (!resumed.IsSuccess) return Unwritten(runId, resumed.Error, resumed.ErrorCode);

                if (!queue.Wake(runId))
                    logger.LogError("Run {RunId} was queued after its transcription but the worker could not be woken (shutting down); the next start claims it.", runId);
                await notifier.RunProgressAsync(workspaceId, runId, resumed.Value!.Status, resumed.Value.CurrentStep, null, ct);
                return Accepted();
            }

            case TranscriptionStates.Failed:
            {
                if (string.IsNullOrWhiteSpace(report.Error)) return Invalid("A failure says what failed.");
                var reason = report.Error.Trim();
                if (reason.Length > MaxErrorCharacters) reason = reason[..MaxErrorCharacters];
                var failed = await runs.FailAfterVpsAsync(workspaceId, runId,
                    new FailAfterVpsCommand(step, stepLogId, $"The media server could not transcribe the upload: {reason}"), ct);
                if (!failed.IsSuccess) return Unwritten(runId, failed.Error, failed.ErrorCode);

                await notifier.RunProgressAsync(workspaceId, runId, AgentRunStatuses.Failed, step, null, ct);
                await staging.ClearRunAsync(failed.Value!, ct);
                return Accepted();
            }

            default:
                return Invalid($"\"{report.State}\" is not a transcription state.");
        }
    }

    /// <summary>
    /// How the cutting of a run's Shorts is going. The run is read first, because where it waits says what comes next: cut after
    /// generation (<c>vps_ffmpeg_slicing</c>), it goes on to QA; cut again after a QA revision (<c>channel_qa_agent</c>), to the planner.
    /// A report of fewer or more clips than the run has Shorts fails the run, since its drafts could not be matched to their files.
    /// A completed cut records each clip as an AI-made video of the run, named as the media server lists it, before the run moves: a
    /// list that fails answers 503 with nothing written, so the server sends the report again. Each clip is then announced
    /// (<c>MediaMade</c>), so the open app saves it into the library.
    /// </summary>
    private async Task<IActionResult> SliceAsync(Guid workspaceId, MediaEvent report, CancellationToken ct)
    {
        if (report.RunId is not { } runId || runId == Guid.Empty) return Invalid("A slicing report names its run.");
        if (report.StepLogId is not { } stepLogId || stepLogId == Guid.Empty) return Invalid("A slicing report names its step's log.");
        if (report.State is not (TranscriptionStates.Waiting or TranscriptionStates.Started or TranscriptionStates.Completed or TranscriptionStates.Failed))
            return Invalid($"\"{report.State}\" is not a slicing state.");

        var read = await runs.GetAsync(workspaceId, runId, ct);
        if (!read.IsSuccess) return Unwritten(runId, read.Error, read.ErrorCode);
        var run = read.Value!;
        var step = run.CurrentStep;
        if (run.Status != AgentRunStatuses.WaitingForVps
            || step is not (AgentRunSteps.VpsFfmpegSlicing or AgentRunSteps.ChannelQaAgent))
            return Unwritten(runId, $"The run is {run.Status} at {step}, not waiting for its Shorts to be cut.", StoreFailureCodes.Conflict);

        switch (report.State)
        {
            case TranscriptionStates.Waiting:
            case TranscriptionStates.Started:
                await notifier.RunProgressAsync(workspaceId, runId, AgentRunStatuses.WaitingForVps, step, null, ct);
                return Accepted();

            case TranscriptionStates.Completed:
            {
                var clips = report.DerivedMediaIds;
                if (clips is null || clips.Count == 0 || clips.Any(id => id == Guid.Empty) || clips.Distinct().Count() != clips.Count)
                    return Invalid("A cut that completed names each clip it made, once.");
                if (report.DurationMs is < 0) return Invalid("A duration cannot be negative.");

                int shorts;
                try
                {
                    shorts = RepurposeOutputs.From(run).Shorts?.Cuts.Count ?? 0;
                }
                catch (RepurposeStepException ex)
                {
                    return await FailSliceAsync(workspaceId, runId, step, stepLogId, ex.Message, ct);
                }

                if (clips.Count != shorts)
                    return await FailSliceAsync(workspaceId, runId, step, stepLogId, $"The media server cut {clips.Count} clips for {shorts} Shorts.", ct);

                var listed = await media.ListAsync(workspaceId, ct);
                if (!listed.IsSuccess) return Unwritten(runId, listed.Error, listed.ErrorCode);
                var onServer = listed.Value!.Media.Where(m => m.Kind == MediaKinds.Derived).ToDictionary(m => m.MediaId);
                var made = new List<MadeMedia>(clips.Count);
                foreach (var clip in clips)
                {
                    if (!onServer.TryGetValue(clip, out var item))
                        return await FailSliceAsync(workspaceId, runId, step, stepLogId, $"The media server reported clip {clip}, which it does not list as a clip.", ct);
                    if (MediaUploadToken.KindOf(item.ContentType) != MediaFileKinds.Video)
                        return await FailSliceAsync(workspaceId, runId, step, stepLogId, $"The media server lists clip {clip} as {item.ContentType}, not a video.", ct);
                    made.Add(new MadeMedia(clip, MediaFileKinds.Video, item.Name, item.ContentType));
                }

                var recorded = await staged.RecordMadeAsync(workspaceId, new RecordMadeMediaCommand(runId, made), ct);
                if (!recorded.IsSuccess) return Unwritten(runId, recorded.Error, recorded.ErrorCode);
                foreach (var clip in recorded.Value!)
                    await notifier.MediaMadeAsync(workspaceId, clip.Id, clip.Kind, clip.Origin, ct);

                var next = step == AgentRunSteps.VpsFfmpegSlicing ? AgentRunSteps.ChannelQaAgent : AgentRunSteps.PlannerInsertion;
                var resumed = await runs.ResumeAfterVpsAsync(workspaceId, runId,
                    new ResumeAfterVpsCommand(step, next, stepLogId, JsonSerializer.SerializeToElement(new { derivedMediaIds = clips }), report.DurationMs, clips), ct);
                if (!resumed.IsSuccess) return Unwritten(runId, resumed.Error, resumed.ErrorCode);

                if (!queue.Wake(runId))
                    logger.LogError("Run {RunId} was queued after its Shorts were cut but the worker could not be woken (shutting down); the next start claims it.", runId);
                await notifier.RunProgressAsync(workspaceId, runId, resumed.Value!.Status, resumed.Value.CurrentStep, null, ct);
                return Accepted();
            }

            default:
            {
                if (string.IsNullOrWhiteSpace(report.Error)) return Invalid("A failure says what failed.");
                var reason = report.Error.Trim();
                if (reason.Length > MaxErrorCharacters) reason = reason[..MaxErrorCharacters];
                return await FailSliceAsync(workspaceId, runId, step, stepLogId, $"The media server could not cut the Shorts: {reason}", ct);
            }
        }
    }

    private async Task<IActionResult> FailSliceAsync(Guid workspaceId, Guid runId, string step, Guid stepLogId, string reason, CancellationToken ct)
    {
        var failed = await runs.FailAfterVpsAsync(workspaceId, runId, new FailAfterVpsCommand(step, stepLogId, reason), ct);
        if (!failed.IsSuccess) return Unwritten(runId, failed.Error, failed.ErrorCode);
        await notifier.RunProgressAsync(workspaceId, runId, AgentRunStatuses.Failed, step, null, ct);
        await staging.ClearRunAsync(failed.Value!, ct);
        return Accepted();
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

    /// <summary>A report that could not be written: one the store refused is said with its code; the server sets it aside unless it is 503.</summary>
    private ObjectResult Unwritten(Guid runId, string? error, string? code)
    {
        logger.LogError("A media server report for run {RunId} was not written ({Code}): {Error}", runId, code, error);
        return Refuse(StoreAnswers.StatusFor(code), error ?? "The report could not be written.", code);
    }

    private IActionResult? NotTheMediaServer() =>
        HttpContext.Items[ApiCallerKeys.CallerItem] as string == RepurposingMediaSettings.Caller
            ? null
            : Refuse(StatusCodes.Status403Forbidden, "Only the media server's key opens these routes.", StoreFailureCodes.Forbidden);

    private ObjectResult Invalid(string error) => Refuse(StatusCodes.Status400BadRequest, error, StoreFailureCodes.InvalidRequest);

    private ObjectResult Refuse(int status, string error, string? code) => StatusCode(status, new { error, code });
}
