using GeekAPI.Controllers.Workflow.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Services.ContentCreator.MultiAgent;

/// <summary>
/// What a workspace's connections hear about its multi-agent runs, on <see cref="WorkflowRealtimeHub"/> after <c>JoinAgentRuns</c>. Ids
/// and states only; the app reads the rest through api/geek-content-creator/*.
/// </summary>
public interface IAgentRunNotifier
{
    /// <summary>A run moved: a new status or step, or a step's record started or finished (<paramref name="stepSeq"/>).</summary>
    Task RunProgressAsync(Guid workspaceId, Guid runId, string status, string currentStep, long? stepSeq, CancellationToken ct);

    /// <summary>The media server stored an upload for the workspace.</summary>
    Task MediaStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct);

    /// <summary>
    /// AI made a file and the media server holds it: the open app saves it into the library at once. Sent for every AI-made file, of
    /// any kind, as it is recorded.
    /// </summary>
    Task MediaMadeAsync(Guid workspaceId, Guid mediaId, string kind, string origin, CancellationToken ct);

    /// <summary>A draft was edited.</summary>
    Task DraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct);

    /// <summary>A draft was deleted.</summary>
    Task DraftRemovedAsync(Guid workspaceId, Guid draftId, CancellationToken ct);
}

/// <summary>
/// Sends to the workspace's agent-run group alone. A send that fails is logged as an error and not thrown: the run's row in
/// GeekRepository is the truth, a page that missed an event catches up by reading the steps after the last one it saw, and a run must
/// not fail because a screen was not listening.
/// </summary>
public sealed class AgentRunNotifier(IHubContext<WorkflowRealtimeHub> hub, ILogger<AgentRunNotifier> logger) : IAgentRunNotifier
{
    public const string AgentRunUpdated = "AgentRunUpdated";
    public const string MediaStored = "MediaStored";
    public const string MediaMade = "MediaMade";
    public const string DraftUpdated = "DraftUpdated";
    public const string DraftRemoved = "DraftRemoved";

    public Task RunProgressAsync(Guid workspaceId, Guid runId, string status, string currentStep, long? stepSeq, CancellationToken ct) =>
        SendAsync(workspaceId, AgentRunUpdated, new { runId, status, currentStep, stepSeq }, ct);

    public Task MediaStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        SendAsync(workspaceId, MediaStored, new { mediaId }, ct);

    public Task MediaMadeAsync(Guid workspaceId, Guid mediaId, string kind, string origin, CancellationToken ct) =>
        SendAsync(workspaceId, MediaMade, new { mediaId, kind, origin }, ct);

    public Task DraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) =>
        SendAsync(workspaceId, DraftUpdated, new { draftId }, ct);

    public Task DraftRemovedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) =>
        SendAsync(workspaceId, DraftRemoved, new { draftId }, ct);

    private async Task SendAsync(Guid workspaceId, string method, object message, CancellationToken ct)
    {
        try
        {
            await hub.Clients.Group(WorkflowRealtimeHub.AgentRunsGroup(workspaceId)).SendAsync(method, message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "{Method} could not be sent to workspace {WorkspaceId}; the row stays the truth.", method, workspaceId);
        }
    }
}
