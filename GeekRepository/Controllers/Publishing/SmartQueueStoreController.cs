using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Publishing;

/// <summary>Internal GeekRepository endpoints for <see cref="ISmartQueueStore"/>.</summary>
[ApiController]
[Route("repo/publishing/queues")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class SmartQueueStoreController(ISmartQueueStore store) : ControllerBase
{
    [HttpGet("{workspaceId:guid}")]
    public async Task<IActionResult> List(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await store.ListAsync(workspaceId, ct));

    [HttpGet("{workspaceId:guid}/{queueId:guid}")]
    public async Task<IActionResult> Get(Guid workspaceId, Guid queueId, CancellationToken ct) =>
        ToAction(this, await store.GetAsync(workspaceId, queueId, ct));

    [HttpPost("{workspaceId:guid}")]
    public async Task<IActionResult> Create(Guid workspaceId, [FromBody] CreateSmartQueueCommand command, CancellationToken ct) =>
        ToAction(this, await store.CreateAsync(workspaceId, command, ct));

    [HttpPut("{workspaceId:guid}/{queueId:guid}")]
    public async Task<IActionResult> Update(Guid workspaceId, Guid queueId, [FromBody] UpdateSmartQueueCommand command, CancellationToken ct) =>
        ToAction(this, await store.UpdateAsync(workspaceId, queueId, command, ct));

    [HttpPut("{workspaceId:guid}/{queueId:guid}/pause")]
    public async Task<IActionResult> SetPaused(Guid workspaceId, Guid queueId, [FromBody] SetSmartQueuePausedCommand command, CancellationToken ct) =>
        ToAction(this, await store.SetPausedAsync(workspaceId, queueId, command, ct));

    [HttpDelete("{workspaceId:guid}/{queueId:guid}")]
    public async Task<IActionResult> Delete(Guid workspaceId, Guid queueId, CancellationToken ct) =>
        ToAction(this, await store.DeleteAsync(workspaceId, queueId, ct));

    [HttpPut("{workspaceId:guid}/{queueId:guid}/slots")]
    public async Task<IActionResult> ReplaceSlots(Guid workspaceId, Guid queueId, [FromBody] ReplaceSmartQueueSlotsCommand command, CancellationToken ct) =>
        ToAction(this, await store.ReplaceSlotsAsync(workspaceId, queueId, command, ct));

    [HttpPost("{workspaceId:guid}/{queueId:guid}/items")]
    public async Task<IActionResult> EnqueueItem(Guid workspaceId, Guid queueId, [FromBody] EnqueueSmartQueueItemCommand command, CancellationToken ct) =>
        ToAction(this, await store.EnqueueItemAsync(workspaceId, queueId, command, ct));

    [HttpDelete("{workspaceId:guid}/{queueId:guid}/items/{itemId:guid}")]
    public async Task<IActionResult> RemoveItem(Guid workspaceId, Guid queueId, Guid itemId, CancellationToken ct) =>
        ToAction(this, await store.RemoveItemAsync(workspaceId, queueId, itemId, ct));

    [HttpPost("{workspaceId:guid}/{queueId:guid}/items/{itemId:guid}/scheduled")]
    public async Task<IActionResult> MarkScheduled(
        Guid workspaceId, Guid queueId, Guid itemId, [FromBody] MarkSmartQueueItemScheduledCommand command, CancellationToken ct) =>
        ToAction(this, await store.MarkItemScheduledAsync(workspaceId, queueId, itemId, command, ct));

    [HttpPost("{workspaceId:guid}/recycle")]
    public async Task<IActionResult> Recycle(Guid workspaceId, [FromBody] RecycleSmartQueueItemCommand command, CancellationToken ct) =>
        ToAction(this, await store.RecycleItemToWaitingDraftAsync(workspaceId, command, ct));

    [HttpGet("evergreen/pending")]
    public async Task<IActionResult> ListPendingEvergreen(CancellationToken ct) =>
        ToAction(this, await store.ListPendingEvergreenRecyclesAsync(ct));

    [HttpGet("{workspaceId:guid}/accounts/{accountId:guid}/occupied")]
    public async Task<IActionResult> ListOccupied(
        Guid workspaceId, Guid accountId, [FromQuery] DateTimeOffset fromUtc, CancellationToken ct) =>
        ToAction(this, await store.ListOccupiedAccountTimesAsync(workspaceId, accountId, fromUtc, ct));
}
