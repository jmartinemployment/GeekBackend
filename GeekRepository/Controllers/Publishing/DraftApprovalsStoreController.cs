using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Publishing;

/// <summary>
/// repo/publishing/approvals and repo/publishing/review-links: approval state transitions, audit events, draft comments,
/// and external client review magic links.
/// </summary>
[ApiController]
[Route("repo/publishing")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class DraftApprovalsStoreController(IDraftApprovalStore approvals, IClientReviewLinkStore reviewLinks) : ControllerBase
{
    [HttpPost("drafts/{draftId:guid}/transition")]
    public async Task<IActionResult> Transition(Guid draftId, [FromBody] TransitionDraftReviewCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A review transition") : ToAction(this, await approvals.TransitionReviewAsync(workspaceId, draftId, command, ct));
    }

    [HttpGet("drafts/{draftId:guid}/approval-events")]
    public async Task<IActionResult> ListEvents(Guid draftId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await approvals.ListApprovalEventsAsync(workspaceId, draftId, ct));
    }

    [HttpGet("drafts/{draftId:guid}/comments")]
    public async Task<IActionResult> ListComments(Guid draftId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await approvals.ListCommentsAsync(workspaceId, draftId, ct));
    }

    [HttpPost("drafts/{draftId:guid}/comments")]
    public async Task<IActionResult> AddComment(Guid draftId, [FromBody] CreateDraftCommentCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A comment") : ToAction(this, await approvals.AddCommentAsync(workspaceId, draftId, command, ct));
    }

    [HttpPut("drafts/{draftId:guid}/comments/{commentId:guid}/resolve")]
    public async Task<IActionResult> ResolveComment(Guid draftId, Guid commentId, [FromBody] ResolveDraftCommentCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A resolution flag") : ToAction(this, await approvals.ResolveCommentAsync(workspaceId, draftId, commentId, command, ct));
    }

    [HttpPost("review-links")]
    public async Task<IActionResult> CreateReviewLink([FromBody] CreateClientReviewLinkCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A client review link") : ToAction(this, await reviewLinks.CreateAsync(workspaceId, command, ct));
    }

    [HttpGet("review-links")]
    public async Task<IActionResult> ListReviewLinks(CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await reviewLinks.ListAsync(workspaceId, ct));
    }

    [HttpPost("review-links/{linkId:guid}/revoke")]
    public async Task<IActionResult> RevokeReviewLink(Guid linkId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await reviewLinks.RevokeAsync(workspaceId, linkId, ct));
    }

    [HttpGet("review-links/by-token-hash/{tokenHash}")]
    public async Task<IActionResult> GetByTokenHash(string tokenHash, CancellationToken ct) =>
        ToAction(this, await reviewLinks.GetByTokenHashAsync(tokenHash, ct));
}
