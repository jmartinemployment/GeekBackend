using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Publishing;

[ApiController]
[Route("repo/workspaces/{workspaceId:guid}/publishing/ideas")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class ListeningIdeasStoreController(IListeningIdeasStore store) : ControllerBase
{
    [HttpPost("digests")]
    public async Task<IActionResult> SaveDigest(
        Guid workspaceId, [FromBody] SaveListeningDigestCommand? command, CancellationToken ct) =>
        ToAction(this, await store.SaveDigestWithIdeasAsync(workspaceId, command!, ct));

    [HttpGet]
    public async Task<IActionResult> ListIdeas(
        Guid workspaceId, [FromQuery] string? status = null, [FromQuery] int limit = 100, CancellationToken ct = default) =>
        ToAction(this, await store.ListIdeasAsync(workspaceId, status, limit, ct));

    [HttpGet("{ideaId:guid}")]
    public async Task<IActionResult> GetIdea(Guid workspaceId, Guid ideaId, CancellationToken ct) =>
        ToAction(this, await store.GetIdeaAsync(workspaceId, ideaId, ct));

    [HttpGet("digests")]
    public async Task<IActionResult> ListDigests(
        Guid workspaceId, [FromQuery] int limit = 10, CancellationToken ct = default) =>
        ToAction(this, await store.ListDigestsAsync(workspaceId, limit, ct));

    [HttpPut("{ideaId:guid}/status")]
    public async Task<IActionResult> UpdateStatus(
        Guid workspaceId, Guid ideaId, [FromBody] UpdateContentIdeaStatusCommand? command, CancellationToken ct) =>
        ToAction(this, await store.UpdateIdeaStatusAsync(workspaceId, ideaId, command!, ct));

    [HttpPost("{ideaId:guid}/promote")]
    public async Task<IActionResult> MarkPromoted(
        Guid workspaceId, Guid ideaId, [FromBody] PromoteContentIdeaCommand? command, CancellationToken ct) =>
        ToAction(this, await store.MarkIdeaPromotedAsync(workspaceId, ideaId, command!, ct));

    [HttpGet("signals/inbox-aggregates")]
    public async Task<IActionResult> GetInboxAggregates(
        Guid workspaceId, [FromQuery] int days = 7, CancellationToken ct = default) =>
        ToAction(this, await store.GetRecentInboxIntentAggregatesAsync(workspaceId, days, ct));

    [HttpGet("signals/dedup-corpus")]
    public async Task<IActionResult> GetDedupCorpus(
        Guid workspaceId, [FromQuery] int days = 30, CancellationToken ct = default) =>
        ToAction(this, await store.GetRecentDeduplicationCorpusAsync(workspaceId, days, ct));
}

[ApiController]
[Route("repo/publishing/ideas")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class ListeningIdeasScheduleStoreController(IListeningIdeasStore store) : ControllerBase
{
    [HttpGet("scheduled-workspaces")]
    public async Task<IActionResult> ListScheduledWorkspaces(CancellationToken ct) =>
        ToAction(this, await store.ListWorkspacesForScheduledDigestAsync(ct));
}
