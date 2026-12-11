using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Services.Social.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Social;

/// <summary>
/// Legacy GeekSocial v1 manual content source and short-post routes, retired (410 Gone) in favor of
/// workspace Brand Brain (/api/workspace/brand) and Geek-Social-v2 repurposing runs (/api/content-creator/runs).
/// Shared internal helpers (<see cref="TenantAsync"/>, <see cref="Answer{T}"/>) remain for active v1 controllers.
/// </summary>
[ApiController]
[Route("api/social/content/sources")]
[Authorize(Policy = GeekSocialAuthConstants.ManagePolicy)]
public sealed class ContentSourcesController : ControllerBase
{
    public const string RetiredCode = "legacy_social_content_retired";
    public const string RetiredMessage =
        "Legacy GeekSocial content endpoint was retired. Use Brand Brain (/api/workspace/brand) and Geek-Social-v2 repurposing runs (/api/content-creator/runs) instead.";

    [HttpPost]
    public IActionResult Create([FromBody] CreateContentSourceCommand? _ = null) => Gone(this);

    [HttpPost("{id:guid}/short-posts")]
    public IActionResult ShortPosts(Guid id, [FromBody] ShortPostRequest? _ = null) => Gone(this);

    [HttpGet]
    public IActionResult List([FromQuery] int limit = 50) => Gone(this);

    internal static ObjectResult Gone(ControllerBase controller) =>
        controller.StatusCode(StatusCodes.Status410Gone, new
        {
            success = false,
            error = RetiredMessage,
            code = RetiredCode,
        });

    internal static async Task<(Guid tenantId, IActionResult? refusal)> TenantAsync(ControllerBase controller, ISocialStore social, CancellationToken ct)
    {
        var subject = controller.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? controller.User.FindFirstValue("sub");
        if (!Guid.TryParse(subject, out var ownerId)) return (Guid.Empty, controller.Forbid());
        var tenant = await social.GetTenantByOwnerAsync(ownerId, ct);
        return tenant.IsSuccess ? (tenant.Value!.Id, null) : (Guid.Empty, controller.Forbid());
    }

    internal static IActionResult Answer<T>(ControllerBase on, GeekApplication.Results.Result<T> result) =>
        result.IsSuccess ? on.Ok(result.Value) : Failure(on, result.Error ?? "The source library failed.", result.ErrorCode);

    private static IActionResult Failure(ControllerBase on, string message, string? code) => code switch
    {
        SocialFailureCodes.InvalidRequest => on.BadRequest(new { error = message, code }),
        SocialFailureCodes.NotFound => on.NotFound(new { error = message, code }),
        SocialFailureCodes.Conflict => on.Conflict(new { error = message, code }),
        SocialFailureCodes.Forbidden => on.StatusCode(StatusCodes.Status403Forbidden, new { error = message, code }),
        SocialFailureCodes.ModelFailed => on.StatusCode(StatusCodes.Status502BadGateway, new { error = message, code }),
        _ => on.StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = message, code = code ?? SocialFailureCodes.StoreUnavailable }),
    };
}
