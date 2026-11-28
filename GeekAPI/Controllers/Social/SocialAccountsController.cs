using GeekAPI.Auth;
using GeekAPI.Services.Social.Connector;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Social;

[ApiController]
[Route("api/social/accounts")]
[Authorize(Policy = GeekSocialAuthConstants.ManagePolicy)]
public sealed class SocialAccountsController(ISocialStore social, SocialDisconnectService disconnect) : ControllerBase
{
    /// <summary>
    /// Disconnects the account: the platform is told to stop sending events, then the account, its token and everything
    /// held about it are deleted. Answers what was deleted and whether the platform was told. Another tenant's account is 404.
    /// </summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Disconnect(Guid id, CancellationToken ct)
    {
        var (tenantId, refusal) = await ContentSourcesController.TenantAsync(this, social, ct);
        if (refusal is not null) return refusal;

        var result = await disconnect.DisconnectAsync(tenantId, id, ct);
        if (result.IsSuccess) return Ok(result.Value);

        return result.ErrorCode switch
        {
            SocialFailureCodes.NotFound => NotFound(new { error = result.Error, code = result.ErrorCode }),
            SocialFailureCodes.InvalidRequest => BadRequest(new { error = result.Error, code = result.ErrorCode }),
            SocialFailureCodes.Conflict => Conflict(new { error = result.Error, code = result.ErrorCode }),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = result.Error, code = result.ErrorCode ?? SocialFailureCodes.StoreUnavailable }),
        };
    }
}
