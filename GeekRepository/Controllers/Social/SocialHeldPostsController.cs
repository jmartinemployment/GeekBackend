using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Social;

/// <summary>
/// repo/social/held-posts: posts held until their time. Holding, listing and cancelling are a tenant's own and carry the
/// tenant header. Claiming, recording an outcome, finishing, listing every queued post and failing stale claims are platform
/// operations a timer or a restart makes: they carry no tenant and read the post's own.
/// </summary>
[ApiController]
[Route("repo/social/held-posts")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class SocialHeldPostsController : ControllerBase
{
    private readonly ISocialStore _social;

    public SocialHeldPostsController(ISocialStore social) => _social = social;

    [HttpPost]
    public async Task<IActionResult> Hold([FromBody] HoldPostCommand command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A post is required.");
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await _social.HoldPostAsync(tenantId, command, ct));
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int limit = 0, CancellationToken ct = default)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await _social.ListHeldPostsAsync(tenantId, limit, ct));
    }

    [HttpGet("queued")]
    public async Task<IActionResult> Queued(CancellationToken ct) =>
        SocialResults.ToAction(this, await _social.ListQueuedHeldPostsAsync(ct));

    [HttpPost("{id:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid id, [FromBody] HeldPostAtCommand command, CancellationToken ct)
    {
        if (command is null) return BadRequest("at is required.");
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await _social.CancelHeldPostAsync(tenantId, id, command, ct));
    }

    [HttpPost("{id:guid}/claim")]
    public async Task<IActionResult> Claim(Guid id, [FromBody] HeldPostAtCommand command, CancellationToken ct)
    {
        if (command is null) return BadRequest("at is required.");
        return SocialResults.ToAction(this, await _social.ClaimHeldPostAsync(id, command, ct));
    }

    [HttpPut("{id:guid}/targets/{targetId:guid}")]
    public async Task<IActionResult> RecordTarget(Guid id, Guid targetId, [FromBody] RecordHeldTargetOutcomeCommand command, CancellationToken ct)
    {
        if (command is null) return BadRequest("An outcome is required.");
        return SocialResults.ToAction(this, await _social.RecordHeldTargetOutcomeAsync(id, targetId, command, ct));
    }

    [HttpPost("{id:guid}/finish")]
    public async Task<IActionResult> Finish(Guid id, [FromBody] FinishHeldPostCommand command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A state is required.");
        return SocialResults.ToAction(this, await _social.FinishHeldPostAsync(id, command, ct));
    }

    [HttpPost("fail-stale")]
    public async Task<IActionResult> FailStale([FromBody] FailStaleHeldPostsCommand command, CancellationToken ct)
    {
        if (command is null) return BadRequest("claimedBefore and at are required.");
        return SocialResults.ToAction(this, await _social.FailStaleHeldPostsAsync(command, ct));
    }
}
