using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Publishing;

/// <summary>Internal store endpoints (<c>repo/publishing/inbox/*</c>) for unified social inbox operations.</summary>
[ApiController]
[Route("repo/publishing/inbox")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class InboxStoreController(IInboxStore inbox) : ControllerBase
{
    [HttpGet("webhook-accounts")]
    public async Task<IActionResult> FindWebhookAccounts([FromQuery] string? platform, [FromQuery] string? platformAccountId, CancellationToken ct) =>
        ToAction(this, await inbox.FindWebhookAccountsAsync(platform ?? "", platformAccountId ?? "", ct));

    [HttpPost("messages")]
    public async Task<IActionResult> UpsertMessage([FromBody] UpsertInboxMessageCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "An inbox message")
            : ToAction(this, await inbox.UpsertMessageAsync(workspaceId, command, ct));
    }

    [HttpGet("threads")]
    public async Task<IActionResult> ListThreads(
        [FromQuery] string? status,
        [FromQuery] string? platform,
        [FromQuery] Guid? assignedToUserId,
        [FromQuery] bool slaBreachedOnly = false,
        [FromQuery] int limit = 100,
        [FromQuery] string? channelType = null,
        CancellationToken ct = default)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await inbox.ListThreadsAsync(workspaceId, status, platform, assignedToUserId, slaBreachedOnly, limit, ct, channelType));
    }

    [HttpPost("threads/{threadId:guid}/read")]
    public async Task<IActionResult> MarkThreadRead(Guid threadId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await inbox.MarkThreadReadAsync(workspaceId, threadId, ct));
    }

    [HttpGet("threads/{threadId:guid}")]
    public async Task<IActionResult> GetThread(Guid threadId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await inbox.GetThreadDetailAsync(workspaceId, threadId, ct));
    }

    [HttpPut("threads/{threadId:guid}/assign")]
    public async Task<IActionResult> AssignThread(Guid threadId, [FromBody] AssignInboxThreadCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "An assignment command")
            : ToAction(this, await inbox.AssignThreadAsync(workspaceId, threadId, command, ct));
    }

    [HttpPut("threads/{threadId:guid}/status")]
    public async Task<IActionResult> UpdateStatus(Guid threadId, [FromBody] UpdateInboxThreadStatusCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "A status update command")
            : ToAction(this, await inbox.UpdateThreadStatusAsync(workspaceId, threadId, command, ct));
    }

    [HttpPost("threads/{threadId:guid}/lock")]
    public async Task<IActionResult> AcquireLock(Guid threadId, [FromBody] AcquireInboxLockCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "A lock command")
            : ToAction(this, await inbox.AcquireLockAsync(workspaceId, threadId, command, ct));
    }

    [HttpPost("threads/{threadId:guid}/unlock")]
    public async Task<IActionResult> ReleaseLock(Guid threadId, [FromBody] ReleaseInboxLockCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "An unlock command")
            : ToAction(this, await inbox.ReleaseLockAsync(workspaceId, threadId, command, ct));
    }

    [HttpPost("threads/{threadId:guid}/reply")]
    public async Task<IActionResult> RecordReply(Guid threadId, [FromBody] RecordOutboundReplyCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "An outbound reply command")
            : ToAction(this, await inbox.RecordOutboundReplyAsync(workspaceId, threadId, command, ct));
    }

    [HttpGet("sla/pending")]
    public async Task<IActionResult> ListPendingSla(CancellationToken ct) =>
        ToAction(this, await inbox.ListPendingSlaAsync(ct));

    [HttpPost("sla/{threadId:guid}/breach")]
    public async Task<IActionResult> MarkSlaBreached(Guid threadId, [FromBody] MarkInboxSlaBreachedCommand? command, CancellationToken ct) =>
        command is null
            ? Missing(this, "An SLA breach command")
            : ToAction(this, await inbox.MarkSlaBreachedAsync(threadId, command, ct));

    [HttpGet("saved-replies")]
    public async Task<IActionResult> ListSavedReplies(CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await inbox.ListSavedRepliesAsync(workspaceId, ct));
    }

    [HttpPost("saved-replies")]
    public async Task<IActionResult> CreateSavedReply([FromBody] SaveInboxSavedReplyCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "A saved reply")
            : ToAction(this, await inbox.CreateSavedReplyAsync(workspaceId, command, ct));
    }

    [HttpPut("saved-replies/{replyId:guid}")]
    public async Task<IActionResult> UpdateSavedReply(Guid replyId, [FromBody] SaveInboxSavedReplyCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null
            ? Missing(this, "A saved reply")
            : ToAction(this, await inbox.UpdateSavedReplyAsync(workspaceId, replyId, command, ct));
    }

    [HttpDelete("saved-replies/{replyId:guid}")]
    public async Task<IActionResult> DeleteSavedReply(Guid replyId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await inbox.DeleteSavedReplyAsync(workspaceId, replyId, ct));
    }
}
