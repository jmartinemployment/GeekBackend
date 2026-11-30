using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Services.Social.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Social;

/// <summary>The articles on the business's own site, from its own crawl, and short posts proposed from one. Nothing is stored or sent.</summary>
[ApiController]
[Route("api/social/content/articles")]
[Authorize(Policy = GeekSocialAuthConstants.ManagePolicy)]
public sealed class ContentArticlesController(OwnSiteArticles articles, ISocialStore social, ShortPostService shortPosts) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var (_, refusal) = await ContentSourcesController.TenantAsync(this, social, ct);
        if (refusal is not null) return refusal;
        return OwnerId() is { } owner ? ContentSourcesController.Answer(this, await articles.ListAsync(owner, ct)) : Forbid();
    }

    [HttpPost("short-posts")]
    public async Task<IActionResult> ShortPosts([FromBody] ArticleShortPostRequest request, CancellationToken ct)
    {
        var (tenantId, refusal) = await ContentSourcesController.TenantAsync(this, social, ct);
        if (refusal is not null) return refusal;
        if (OwnerId() is not { } owner) return Forbid();
        return ContentSourcesController.Answer(this, await shortPosts.GenerateAsync(
            tenantId, stop => articles.ReadAsync(tenantId, owner, request.RunId, request.PageId, stop), request.Count, ct));
    }

    /// <summary>The signed-in person, who owns the tenant and their own crawls.</summary>
    private Guid? OwnerId() =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id) ? id : null;
}
