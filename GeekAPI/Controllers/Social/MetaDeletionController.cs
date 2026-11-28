using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Social;

/// <summary>
/// Meta's deauthorize and data-deletion callbacks, and the status page Meta shows the person. They are public by necessity:
/// ApiKeyMiddleware lets exactly these paths through, and the <c>signed_request</c> in each POST, checked against the app
/// secret before it is read, is what authenticates it. A request that fails the check deletes nothing. The data-deletion
/// answer is Meta's documented JSON, <c>{ url, confirmation_code }</c>; a deletion that could not be carried out is a
/// failure status, never that answer.
/// </summary>
[ApiController]
[Route("api/social/webhooks/meta")]
public sealed class MetaDeletionController(
    MetaOptions meta,
    MetaDeletionService deletion,
    ISocialAccountRemover accounts,
    ILogger<MetaDeletionController> logger) : ControllerBase
{
    [HttpPost("data-deletion")]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> DataDeletion([FromForm(Name = "signed_request")] string? signedRequest, CancellationToken ct)
    {
        var user = MetaSignedRequest.ReadUserId(signedRequest, meta.AppSecret);
        if (!user.IsSuccess) return Refused(user.Error!, user.ErrorCode);

        var code = await deletion.DataDeletionAsync(user.Value!, ct);
        if (!code.IsSuccess) return Refused(code.Error!, code.ErrorCode);

        var url = $"{Request.Scheme}://{Request.Host}/api/social/webhooks/meta/data-deletion-status?code={Uri.EscapeDataString(code.Value!)}";
        return Ok(new { url, confirmation_code = code.Value });
    }

    [HttpPost("deauthorize")]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> Deauthorize([FromForm(Name = "signed_request")] string? signedRequest, CancellationToken ct)
    {
        var user = MetaSignedRequest.ReadUserId(signedRequest, meta.AppSecret);
        if (!user.IsSuccess) return Refused(user.Error!, user.ErrorCode);

        var removed = await deletion.DeauthorizeAsync(user.Value!, ct);
        return removed.IsSuccess ? Ok(new { removed = removed.Value }) : Refused(removed.Error!, removed.ErrorCode);
    }

    [HttpGet("data-deletion-status")]
    public async Task<IActionResult> Status([FromQuery] string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return BadRequest(new { error = "code is required.", code = SocialFailureCodes.InvalidRequest });

        var request = await accounts.GetDeletionRequestAsync(code, ct);
        if (request.IsSuccess)
            return Ok(new
            {
                confirmation_code = request.Value!.ConfirmationCode,
                requested_at = request.Value.RequestedAt,
                status = request.Value.Status,
                accounts_removed = request.Value.AccountsRemoved,
            });

        return request.ErrorCode == SocialFailureCodes.NotFound
            ? NotFound(new { error = "No deletion request has that code, or it was deleted after 30 days.", code = SocialFailureCodes.NotFound })
            : Refused(request.Error!, request.ErrorCode);
    }

    private IActionResult Refused(string error, string? errorCode)
    {
        logger.LogWarning("A Meta deletion callback was refused ({Code}): {Reason}", errorCode, error);
        var status = errorCode switch
        {
            SocialFailureCodes.NotConfigured => StatusCodes.Status503ServiceUnavailable,
            SocialFailureCodes.Forbidden => StatusCodes.Status403Forbidden,
            SocialFailureCodes.InvalidRequest => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status503ServiceUnavailable,
        };
        return StatusCode(status, new { error, code = errorCode ?? SocialFailureCodes.StoreUnavailable });
    }
}
