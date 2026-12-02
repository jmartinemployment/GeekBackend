using GeekAPI.Controllers.Repurposing.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Services.Repurposing;

/// <summary>What the app hears on <see cref="RepurposeHub"/>. Ids and states only; the app reads the rest through api/repurposing/*.</summary>
public interface IRepurposeProgressNotifier
{
    /// <summary>A workflow moved: a new status or step, or a step log started or finished (<paramref name="stepLogSeq"/>).</summary>
    Task WorkflowProgressAsync(Guid tenantId, Guid workflowId, string status, string currentStep, long? stepLogSeq, CancellationToken ct);

    /// <summary>The media server stored an upload for the tenant.</summary>
    Task MediaStoredAsync(Guid tenantId, Guid mediaId, CancellationToken ct);

    /// <summary>A held post was written or changed.</summary>
    Task HeldPostUpdatedAsync(Guid tenantId, Guid heldPostId, string status, CancellationToken ct);
}

/// <summary>
/// Sends to the tenant's group alone. A send that fails is logged as an error and not thrown: the workflow's row in GeekRepository
/// is the truth, a page that missed an event catches up by reading the step logs after the last one it saw, and a workflow must not
/// fail because a screen was not listening.
/// </summary>
public sealed class RepurposeProgressNotifier(IHubContext<RepurposeHub> hub, ILogger<RepurposeProgressNotifier> logger) : IRepurposeProgressNotifier
{
    public const string WorkflowProgressUpdated = "WorkflowProgressUpdated";
    public const string MediaStored = "MediaStored";
    public const string HeldPostUpdated = "HeldPostUpdated";

    public Task WorkflowProgressAsync(Guid tenantId, Guid workflowId, string status, string currentStep, long? stepLogSeq, CancellationToken ct) =>
        SendAsync(tenantId, WorkflowProgressUpdated, new { workflowId, status, currentStep, stepLogSeq }, ct);

    public Task MediaStoredAsync(Guid tenantId, Guid mediaId, CancellationToken ct) =>
        SendAsync(tenantId, MediaStored, new { mediaId }, ct);

    public Task HeldPostUpdatedAsync(Guid tenantId, Guid heldPostId, string status, CancellationToken ct) =>
        SendAsync(tenantId, HeldPostUpdated, new { heldPostId, status }, ct);

    private async Task SendAsync(Guid tenantId, string method, object message, CancellationToken ct)
    {
        try
        {
            await hub.Clients.Group(RepurposeHub.TenantGroup(tenantId)).SendAsync(method, message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "{Method} could not be sent to tenant {TenantId}; the row stays the truth.", method, tenantId);
        }
    }
}
