using System.Text.Json;
using GeekAPI.Services.Repurposing.Agents;
using GeekAPI.Services.Repurposing.Media;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;

namespace GeekAPI.Services.Repurposing;

/// <summary>
/// The worker's side of a step the media server runs. The step's log is started while the worker still holds the workflow; then the
/// workflow is released as waiting for the media server, and only then is the job sent, so the server's report can never arrive
/// before the workflow is waiting for it. From the release on, this worker holds nothing: a job the server will not take is failed
/// here exactly as the server's own failure report would fail it (<see cref="IRepurposeWorkflowStore.FailAfterVpsAsync"/>).
/// </summary>
public sealed class RepurposeVpsHandoff(
    IRepurposeWorkflowStore workflows,
    IWorkflowStepLogStore stepLogs,
    IVpsMediaClient media,
    IRepurposeProgressNotifier notifier,
    ILogger<RepurposeVpsHandoff> logger)
{
    /// <summary>The step log's agent for a step the media server runs.</summary>
    public const string AgentName = "media_server";

    /// <summary>How long the send and, when it is refused, the failure are given once the workflow is released. Not the worker's
    /// stopping token: a send cut short by a deploy would leave the workflow waiting for a job no one has.</summary>
    private static readonly TimeSpan AfterRelease = TimeSpan.FromSeconds(45);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Hands a video run's transcription to the media server. The worker is done with the workflow when this returns.</summary>
    public async Task TranscribeAsync(RepurposeWorkflow workflow, string lockId, CancellationToken ct)
    {
        const string step = RepurposeWorkflowSteps.VpsTranscription;
        var mediaId = workflow.SourceMediaId ?? throw new RepurposeStepException("A video run names no upload.");

        var log = await stepLogs.StartAsync(workflow.Id, new StartStepLogCommand(
            lockId, step, AgentName, 1, JsonSerializer.SerializeToElement(new { mediaId }, Web), null, null), ct).ConfigureAwait(false);
        if (!log.IsSuccess)
            throw new RepurposeStepException($"The transcription's log could not be started: {log.Error}", log.ErrorCode == RepurposingFailureCodes.LockLost);

        var waiting = await workflows.WaitForVpsAsync(workflow.Id, new WaitForVpsCommand(lockId, step), ct).ConfigureAwait(false);
        if (!waiting.IsSuccess)
            throw new RepurposeStepException($"The workflow could not be handed to the media server: {waiting.Error}", waiting.ErrorCode == RepurposingFailureCodes.LockLost);

        using var afterRelease = new CancellationTokenSource(AfterRelease);
        await notifier.WorkflowProgressAsync(workflow.TenantId, workflow.Id, waiting.Value!.Status, step, log.Value!.Seq, afterRelease.Token).ConfigureAwait(false);

        string reason;
        try
        {
            var queued = await media.QueueTranscriptionAsync(workflow.TenantId, workflow.Id, log.Value.Id, mediaId, afterRelease.Token).ConfigureAwait(false);
            if (queued.IsSuccess) return;
            reason = $"The media server did not take the transcription: {queued.Error}";
        }
        catch (Exception ex)
        {
            // The worker no longer holds the workflow, so nothing above this catches for it: whatever stopped the send fails the run here.
            logger.LogError(ex, "Sending workflow {WorkflowId}'s transcription to the media server threw.", workflow.Id);
            reason = $"The transcription could not be sent to the media server: {ex.GetType().Name}.";
        }

        using var failing = new CancellationTokenSource(AfterRelease);
        var failed = await workflows.FailAfterVpsAsync(workflow.TenantId, workflow.Id, new FailAfterVpsCommand(step, log.Value.Id, reason), failing.Token).ConfigureAwait(false);
        if (failed.IsSuccess)
        {
            await notifier.WorkflowProgressAsync(workflow.TenantId, workflow.Id, RepurposeWorkflowStatuses.Failed, step, null, failing.Token).ConfigureAwait(false);
            return;
        }

        logger.LogCritical(
            "Workflow {WorkflowId} waits for a transcription the media server never took ({Reason}), and could not be failed: {Error}. It waits until an operator fails it.",
            workflow.Id, reason, failed.Error);
    }
}
