using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Social;

[ApiController]
[Route("repo/social/content/sources")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class ContentSourcesController(IContentSourceStore sources) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateContentSourceCommand command, CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await sources.CreateAsync(tenantId, command, ct));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await sources.GetAsync(tenantId, id, ct));
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int limit = 50, CancellationToken ct = default)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await sources.ListAsync(tenantId, limit, ct));
    }
}
