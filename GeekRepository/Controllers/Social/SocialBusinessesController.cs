using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Social;

/// <summary>A customer's business login and the ad accounts, pixels and catalogs it reaches. Every route is one tenant's.</summary>
[ApiController]
[Route("repo/social/businesses")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class SocialBusinessesController : ControllerBase
{
    private readonly ISocialStore _social;

    public SocialBusinessesController(ISocialStore social) => _social = social;

    [HttpPost]
    public async Task<IActionResult> Connect([FromBody] ConnectBusinessCommand command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A business is required.");
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await _social.ConnectBusinessAsync(tenantId, command, ct));
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await _social.ListBusinessConnectionsAsync(tenantId, ct));
    }

    [HttpGet("assets")]
    public async Task<IActionResult> ListAssets(CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await _social.ListBusinessAssetsAsync(tenantId, ct));
    }

    [HttpPut("{businessConnectionId:guid}/assets")]
    public async Task<IActionResult> ReplaceAssets(Guid businessConnectionId, [FromBody] ReplaceBusinessAssetsCommand command, CancellationToken ct)
    {
        if (command is null) return BadRequest("Assets are required.");
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await _social.ReplaceBusinessAssetsAsync(tenantId, businessConnectionId, command, ct));
    }

    /// <summary>The stored ciphertext, for GeekAPI to decrypt. Reachable only with the internal service key.</summary>
    [HttpGet("{businessConnectionId:guid}/credential")]
    public async Task<IActionResult> GetCredential(Guid businessConnectionId, CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await _social.GetBusinessCredentialAsync(tenantId, businessConnectionId, ct));
    }

    [HttpPut("{businessConnectionId:guid}/token")]
    public async Task<IActionResult> StoreToken(Guid businessConnectionId, [FromBody] StoreSocialTokenCommand command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A token is required.");
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await _social.StoreBusinessTokenAsync(tenantId, businessConnectionId, command, ct));
    }

    [HttpPost("{businessConnectionId:guid}/reconnect-required")]
    public async Task<IActionResult> MarkReconnectRequired(Guid businessConnectionId, CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await _social.MarkBusinessReconnectRequiredAsync(tenantId, businessConnectionId, ct));
    }
}
