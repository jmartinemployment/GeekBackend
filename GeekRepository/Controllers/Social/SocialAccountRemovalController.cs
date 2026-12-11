using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Social;

[ApiController]
[Route("repo/social/accounts")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class SocialAccountRemovalController(ISocialAccountRemover accounts) : ControllerBase
{
    /// <summary>Deletes every account a platform's person authorized, for every tenant. A platform's callback names no tenant, so this route takes no tenant header.</summary>
    [HttpPost("remove-by-platform-user")]
    public async Task<IActionResult> RemoveByPlatformUser([FromBody] RemoveByPlatformUserBody body, CancellationToken ct) =>
        SocialResults.ToAction(this, await accounts.RemoveAccountsOfPlatformUserAsync(
            body.Platforms, body.PlatformUserId, body.ConfirmationCode, body.At, body.AdditionalAccountsRemoved, ct));

    /// <summary>Deletes the account, its token and everything held about it for the tenant in the header. Not found for another tenant's account.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Remove(Guid id, CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await accounts.RemoveAccountAsync(tenantId, id, ct));
    }

    [HttpGet("/repo/social/deletion-requests/{code}")]
    public async Task<IActionResult> DeletionRequest(string code, CancellationToken ct) =>
        SocialResults.ToAction(this, await accounts.GetDeletionRequestAsync(code, ct));
}
