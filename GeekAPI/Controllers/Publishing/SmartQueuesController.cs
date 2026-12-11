using GeekAPI.Auth;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Queues;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Publishing;

/// <summary>
/// Smart Queues, weekly time slots, queued items, and Evergreen Recycling controls
/// (<c>/api/publishing/queues/*</c>). Workspace-scoped via JWT subject and RBAC.
/// </summary>
[ApiController]
[Route("api/publishing/queues")]
[Authorize(Policy = PublishingAuthConstants.ManagePolicy)]
public sealed class SmartQueuesController(
    IWorkspaceStore workspaces,
    ISmartQueueStore queueStore,
    SmartQueueService queueService,
    IPublishingNotifier notifier,
    IWorkspaceMemberStore? members = null,
    IScheduler? scheduler = null) : ControllerBase
{
    public sealed record CreateQueueRequest(
        string? Name,
        string? Category,
        string? Platform,
        Guid? AccountId,
        bool EvergreenEnabled = false,
        int MinRecycleDays = 30,
        string? TimeZone = "America/New_York");

    public sealed record UpdateQueueRequest(
        string? Name,
        string? Category,
        bool EvergreenEnabled = false,
        int MinRecycleDays = 30,
        string? TimeZone = "America/New_York");

    public sealed record PauseQueueRequest(bool IsPaused);

    public sealed record ReplaceSlotsRequest(IReadOnlyList<SmartQueueSlotSpec>? Slots);

    public sealed record EnqueueItemRequest(Guid? DraftId);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await queueStore.ListAsync(workspace!.Id, ct));
    }

    [HttpGet("{queueId:guid}")]
    public async Task<IActionResult> Get(Guid queueId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await queueStore.GetAsync(workspace!.Id, queueId, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateQueueRequest? request, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null || request.AccountId is not { } accountId || accountId == Guid.Empty)
            return Failure(this, "A queue name, platform, and connected account id are required.", StoreFailureCodes.InvalidRequest);

        var created = await queueStore.CreateAsync(
            workspace!.Id,
            new CreateSmartQueueCommand(
                request.Name ?? "",
                request.Category ?? "general",
                request.Platform ?? "",
                accountId,
                request.EvergreenEnabled,
                request.MinRecycleDays,
                string.IsNullOrWhiteSpace(request.TimeZone) ? "America/New_York" : request.TimeZone.Trim()),
            ct);

        if (created.IsSuccess)
            await notifier.SmartQueueUpdatedAsync(workspace.Id, created.Value!.Queue.Id, "created", ct);
        return Answer(this, created);
    }

    [HttpPut("{queueId:guid}")]
    public async Task<IActionResult> Update(Guid queueId, [FromBody] UpdateQueueRequest? request, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null)
            return Failure(this, "An update payload is required.", StoreFailureCodes.InvalidRequest);

        var updated = await queueStore.UpdateAsync(
            workspace!.Id,
            queueId,
            new UpdateSmartQueueCommand(
                request.Name ?? "",
                request.Category ?? "general",
                request.EvergreenEnabled,
                request.MinRecycleDays,
                string.IsNullOrWhiteSpace(request.TimeZone) ? "America/New_York" : request.TimeZone.Trim()),
            ct);

        if (updated.IsSuccess)
            await notifier.SmartQueueUpdatedAsync(workspace.Id, queueId, "updated", ct);
        return Answer(this, updated);
    }

    [HttpPut("{queueId:guid}/pause")]
    public async Task<IActionResult> SetPaused(Guid queueId, [FromBody] PauseQueueRequest? request, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ScheduleApprovedDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null)
            return Failure(this, "A pause state is required.", StoreFailureCodes.InvalidRequest);

        var updated = await queueStore.SetPausedAsync(workspace!.Id, queueId, new SetSmartQueuePausedCommand(request.IsPaused), ct);
        if (updated.IsSuccess)
            await notifier.SmartQueueUpdatedAsync(workspace.Id, queueId, request.IsPaused ? "paused" : "resumed", ct);
        return Answer(this, updated);
    }

    [HttpDelete("{queueId:guid}")]
    public async Task<IActionResult> Delete(Guid queueId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageAccounts, ct);
        if (refusal is not null) return refusal;

        var deleted = await queueStore.DeleteAsync(workspace!.Id, queueId, ct);
        if (deleted.IsSuccess)
            await notifier.SmartQueueUpdatedAsync(workspace.Id, queueId, "deleted", ct);
        return Answer(this, deleted);
    }

    [HttpPut("{queueId:guid}/slots")]
    public async Task<IActionResult> ReplaceSlots(Guid queueId, [FromBody] ReplaceSlotsRequest? request, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null)
            return Failure(this, "A slots list is required.", StoreFailureCodes.InvalidRequest);

        var replaced = await queueStore.ReplaceSlotsAsync(workspace!.Id, queueId, new ReplaceSmartQueueSlotsCommand(request.Slots ?? []), ct);
        if (replaced.IsSuccess)
            await notifier.SmartQueueUpdatedAsync(workspace.Id, queueId, "slots_updated", ct);
        return Answer(this, replaced);
    }

    [HttpPost("{queueId:guid}/items")]
    public async Task<IActionResult> EnqueueItem(Guid queueId, [FromBody] EnqueueItemRequest? request, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;
        if (request is null || request.DraftId is not { } draftId || draftId == Guid.Empty)
            return Failure(this, "A draft id is required.", StoreFailureCodes.InvalidRequest);

        var added = await queueStore.EnqueueItemAsync(workspace!.Id, queueId, new EnqueueSmartQueueItemCommand(draftId), ct);
        if (added.IsSuccess)
            await notifier.SmartQueueUpdatedAsync(workspace.Id, queueId, "item_added", ct);
        return Answer(this, added);
    }

    [HttpDelete("{queueId:guid}/items/{itemId:guid}")]
    public async Task<IActionResult> RemoveItem(Guid queueId, Guid itemId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;

        var removed = await queueStore.RemoveItemAsync(workspace!.Id, queueId, itemId, ct);
        if (removed.IsSuccess)
        {
            scheduler?.Forget(EvergreenRecycleWork.WorkKind, itemId);
            await notifier.SmartQueueUpdatedAsync(workspace.Id, queueId, "item_removed", ct);
        }
        return Answer(this, removed);
    }

    /// <summary>
    /// Advances the Smart Queue by scheduling the next approved draft into the next open DST-safe slot,
    /// OR cloning a recycle-eligible evergreen item into a fresh Waiting-for-Approval draft on Planner.
    /// </summary>
    [HttpPost("{queueId:guid}/advance")]
    public async Task<IActionResult> Advance(Guid queueId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ScheduleApprovedDrafts, ct);
        if (refusal is not null) return refusal;

        var result = await queueService.AdvanceNextAsync(workspace!.Id, queueId, ct);
        if (result.IsSuccess
            && result.Value!.Outcome == "scheduled"
            && result.Value.ItemId is { } itemId
            && result.Value.ScheduledFor is { } scheduledFor
            && scheduler is not null)
        {
            var detail = await queueStore.GetAsync(workspace.Id, queueId, ct);
            if (detail.IsSuccess && detail.Value!.Queue.EvergreenEnabled && !detail.Value.Queue.IsPaused)
            {
                scheduler.Watch(new ScheduledItem(
                    EvergreenRecycleWork.WorkKind,
                    itemId,
                    scheduledFor.AddDays(detail.Value.Queue.MinRecycleDays)));
            }
        }

        return Answer(this, result);
    }
}
