using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Social;

[ApiController]
[Route("repo/social/content")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class ContentProfileController(IContentProfileStore content) : ControllerBase
{
    [HttpGet("profile")]
    public async Task<IActionResult> GetProfile(CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await content.GetProfileAsync(tenantId, ct));
    }

    [HttpPut("profile")]
    public async Task<IActionResult> SaveProfile([FromBody] SaveContentProfileCommand command, CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await content.SaveProfileAsync(tenantId, command, ct));
    }

    [HttpGet("ctas")]
    public async Task<IActionResult> ListCtas(CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await content.ListCtasAsync(tenantId, ct));
    }

    [HttpPost("ctas")]
    public async Task<IActionResult> CreateCta([FromBody] CreateContentCallToActionCommand command, CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await content.CreateCtaAsync(tenantId, command, ct));
    }
}
