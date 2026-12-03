using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.MultiAgent;

/// <summary>
/// The worker's side of the steps the media server runs: a video's transcription, and cutting its Shorts. The step's log is started
/// while the worker still holds the workflow; then the workflow is released as waiting for the media server, and only then is the job
/// sent, so the server's report can never arrive before the workflow is waiting for it. From the release on, this worker holds
/// nothing: a job the server will not take is failed here exactly as the server's own failure report would fail it
/// (<see cref="IAgentRunStore.FailAfterVpsAsync"/>). Also the two reads a video run makes of what the server did: the
/// transcript it reported, and whether the clips it cut are still on it. Each wait is given to the watchdog
/// (<see cref="RepurposeVpsWatchdog"/>), which fails the run if no report comes.
/// </summary>
public sealed class RepurposeVpsHandoff(
    IAgentRunStore workflows,
    IAgentRunStepStore stepLogs,
    IVpsMediaClient media,
    IAgentRunNotifier notifier,
    IVpsWaitWatch watchdog,
    IMediaStaging staging,
    ILogger<RepurposeVpsHandoff> logger)
{
    /// <summary>The step log's agent for a step the media server runs.</summary>
    public const string AgentName = "media_server";

    /// <summary>How long the send and, when it is refused, the failure are given once the workflow is released. Not the worker's
    /// stopping token: a send cut short by a deploy would leave the workflow waiting for a job no one has.</summary>
    private static readonly TimeSpan AfterRelease = TimeSpan.FromSeconds(45);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Hands a video run's transcription to the media server. The worker is done with the workflow when this returns.</summary>
    public Task TranscribeAsync(AgentRun workflow, string lockId, CancellationToken ct)
    {
        var mediaId = workflow.SourceMediaId ?? throw new RepurposeStepException("A video run names no upload.");
        return HandOverAsync(
            workflow, new WaitForVpsCommand(lockId, AgentRunSteps.VpsTranscription), new { mediaId }, "the transcription",
            (stepLogId, token) => media.QueueTranscriptionAsync(workflow.WorkspaceId, workflow.Id, stepLogId, mediaId, token), ct);
    }

    /// <summary>
    /// Hands the cutting of a video run's Shorts to the media server, at <paramref name="wait"/>'s step: <c>vps_ffmpeg_slicing</c> after
    /// generation, or <c>channel_qa_agent</c> when a QA revision changed which segments a Short runs over, with the revised outputs and
    /// the QA report written as the workflow is released. The worker is done with the workflow when this returns.
    /// </summary>
    public Task SliceAsync(AgentRun workflow, WaitForVpsCommand wait, IReadOnlyList<ClipCut> cuts, CancellationToken ct)
    {
        var mediaId = workflow.SourceMediaId ?? throw new RepurposeStepException("A video run names no upload.");
        if (cuts.Count == 0) throw new RepurposeStepException("The run has no Shorts to cut.");
        return HandOverAsync(
            workflow, wait, new { mediaId, cuts }, "the cutting of the Shorts",
            (stepLogId, token) => media.QueueSliceAsync(workflow.WorkspaceId, workflow.Id, stepLogId, mediaId, cuts, token), ct);
    }

    private async Task HandOverAsync(
        AgentRun workflow, WaitForVpsCommand wait, object input, string what,
        Func<Guid, CancellationToken, Task<Result<bool>>> send, CancellationToken ct)
    {
        var step = wait.Step;
        var log = await stepLogs.StartAsync(workflow.Id, new StartAgentRunStepCommand(
            wait.LockId, step, AgentName, 1, JsonSerializer.SerializeToElement(input, Web), null, null), ct).ConfigureAwait(false);
        if (!log.IsSuccess)
            throw new RepurposeStepException($"The log of {what} could not be started: {log.Error}", log.ErrorCode == StoreFailureCodes.LockLost);

        var waiting = await workflows.WaitForVpsAsync(workflow.Id, wait, ct).ConfigureAwait(false);
        if (!waiting.IsSuccess)
            throw new RepurposeStepException($"The workflow could not be handed to the media server: {waiting.Error}", waiting.ErrorCode == StoreFailureCodes.LockLost);
        watchdog.Watch(new VpsWait(workflow.Id, workflow.WorkspaceId, step, waiting.Value!.UpdatedAt));

        using var afterRelease = new CancellationTokenSource(AfterRelease);
        await notifier.RunProgressAsync(workflow.WorkspaceId, workflow.Id, waiting.Value!.Status, step, log.Value!.Seq, afterRelease.Token).ConfigureAwait(false);

        string reason;
        try
        {
            var queued = await send(log.Value.Id, afterRelease.Token).ConfigureAwait(false);
            if (queued.IsSuccess) return;
            reason = $"The media server did not take {what}: {queued.Error}";
        }
        catch (Exception ex)
        {
            // The worker no longer holds the workflow, so nothing above this catches for it: whatever stopped the send fails the run here.
            logger.LogError(ex, "Sending workflow {RunId}'s {What} to the media server threw.", workflow.Id, what);
            reason = $"Sending {what} to the media server failed: {ex.GetType().Name}.";
        }

        using var failing = new CancellationTokenSource(AfterRelease);
        var failed = await workflows.FailAfterVpsAsync(workflow.WorkspaceId, workflow.Id, new FailAfterVpsCommand(step, log.Value.Id, reason), failing.Token).ConfigureAwait(false);
        if (failed.IsSuccess)
        {
            await notifier.RunProgressAsync(workflow.WorkspaceId, workflow.Id, AgentRunStatuses.Failed, step, null, failing.Token).ConfigureAwait(false);
            await staging.ClearRunAsync(failed.Value!, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        logger.LogCritical(
            "Workflow {RunId} waits for {What} the media server never took ({Reason}), and could not be failed: {Error}. It waits until an operator fails it.",
            workflow.Id, what, reason, failed.Error);
    }

    /// <summary>
    /// The transcript the media server reported for a video run: the output of its last succeeded transcription log. A run with none,
    /// or one that cannot be read, is a <see cref="RepurposeStepException"/>, as is a store that cannot answer.
    /// </summary>
    public async Task<Transcript> TranscriptAsync(AgentRun workflow, CancellationToken ct)
    {
        var logs = await stepLogs.ListAsync(workflow.WorkspaceId, workflow.Id, null, StoreLimits.MaxListLimit, ct).ConfigureAwait(false);
        if (!logs.IsSuccess) throw new RepurposeStepException($"The run's transcript could not be read: {logs.Error}");
        var transcribed = logs.Value!.LastOrDefault(l =>
            l.Step == AgentRunSteps.VpsTranscription && l.AgentName == AgentName && l.Status == AgentRunStepStatuses.Succeeded);
        if (transcribed?.OutputPayload is not { } output)
            throw new RepurposeStepException("The run has no finished transcription to write from.");
        return Transcript.FromMediaServer(output);
    }

    /// <summary>
    /// Before a video run's drafts are written: one clip for each Short, each still on the media server as a clip of this workspace's.
    /// Anything else, or a server that cannot say, fails the step; a Short is never written without its file.
    /// </summary>
    public async Task CheckClipsAsync(AgentRun workflow, int shorts, CancellationToken ct)
    {
        if (workflow.DerivedMediaIds.Count != shorts)
            throw new RepurposeStepException($"The run has {workflow.DerivedMediaIds.Count} clips for {shorts} Shorts.");
        var listed = await media.ListAsync(workflow.WorkspaceId, ct).ConfigureAwait(false);
        if (!listed.IsSuccess) throw new RepurposeStepException($"Whether the Shorts' clips are on the media server could not be read: {listed.Error}");
        var clips = listed.Value!.Media.Where(m => m.Kind == MediaKinds.Derived).Select(m => m.MediaId).ToHashSet();
        var missing = workflow.DerivedMediaIds.Where(id => !clips.Contains(id)).ToList();
        if (missing.Count > 0)
            throw new RepurposeStepException($"{missing.Count} of the run's {shorts} clips are not on the media server: {string.Join(", ", missing)}.");
    }
}
