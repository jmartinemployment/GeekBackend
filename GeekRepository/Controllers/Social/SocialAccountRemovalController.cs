using GeekApplication.Interfaces.Social;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Social;

[ApiController]
[Route("repo/social/accounts")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class SocialAccountRemovalController(ISocialAccountRemover accounts) : ControllerBase
{
    /// <summary>Deletes the account, its token and everything held about it for the tenant in the header. Not found for another tenant's account.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Remove(Guid id, CancellationToken ct)
    {
        if (!SocialResults.TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return SocialResults.ToAction(this, await accounts.RemoveAccountAsync(tenantId, id, ct));
    }
}
