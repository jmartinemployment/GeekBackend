using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Services.Social.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Social;

/// <summary>Foundation source-library endpoints. A URL is stored; extraction awaits the existing crawler contract.</summary>
[ApiController]
[Route("api/social/content/sources")]
[Authorize(Policy = GeekSocialAuthConstants.ManagePolicy)]
public sealed class ContentSourcesController(IContentSourceStore sources, ISocialStore social, ShortPostService shortPosts) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateContentSourceCommand command, CancellationToken ct)
    {
        var (tenantId, refusal) = await TenantAsync(this, social, ct);
        if (refusal is not null) return refusal;
        return Answer(await sources.CreateAsync(tenantId, command, ct));
    }

    /// <summary>Proposes short posts from one source. Nothing is stored or sent; a person takes a proposal into the post form.</summary>
    [HttpPost("{id:guid}/short-posts")]
    public async Task<IActionResult> ShortPosts(Guid id, [FromBody] ShortPostRequest? request, CancellationToken ct)
    {
        var (tenantId, refusal) = await TenantAsync(this, social, ct);
        if (refusal is not null) return refusal;
        return Answer(await shortPosts.GenerateAsync(tenantId, id, request?.Count ?? ShortPostLimits.DefaultCount, ct));
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int limit = 50, CancellationToken ct = default)
    {
        var (tenantId, refusal) = await TenantAsync(this, social, ct);
        if (refusal is not null) return refusal;
        return Answer(await sources.ListAsync(tenantId, limit, ct));
    }

    internal static async Task<(Guid tenantId, IActionResult? refusal)> TenantAsync(ControllerBase controller, ISocialStore social, CancellationToken ct)
    {
        var subject = controller.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? controller.User.FindFirstValue("sub");
        if (!Guid.TryParse(subject, out var ownerId)) return (Guid.Empty, controller.Forbid());
        var tenant = await social.GetTenantByOwnerAsync(ownerId, ct);
        return tenant.IsSuccess ? (tenant.Value!.Id, null) : (Guid.Empty, controller.Forbid());
    }

    private IActionResult Answer<T>(GeekApplication.Results.Result<T> result) => result.IsSuccess ? Ok(result.Value) : Failure(result.Error ?? "The source library failed.", result.ErrorCode);
    private IActionResult Failure(string message, string? code) => code switch
    {
        SocialFailureCodes.InvalidRequest => BadRequest(new { error = message, code }),
        SocialFailureCodes.NotFound => NotFound(new { error = message, code }),
        SocialFailureCodes.Conflict => Conflict(new { error = message, code }),
        SocialFailureCodes.Forbidden => StatusCode(StatusCodes.Status403Forbidden, new { error = message, code }),
        SocialFailureCodes.ModelFailed => StatusCode(StatusCodes.Status502BadGateway, new { error = message, code }),
        _ => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = message, code = code ?? SocialFailureCodes.StoreUnavailable }),
    };
}
