using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Services.Social.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Social;

/// <summary>The articles on the business's own site, from its own crawl. Legacy short-posts generation is retired (410 Gone).</summary>
[ApiController]
[Route("api/social/content/articles")]
[Authorize(Policy = GeekSocialAuthConstants.ManagePolicy)]
public sealed class ContentArticlesController(OwnSiteArticles articles, ISocialStore social) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var (_, refusal) = await ContentSourcesController.TenantAsync(this, social, ct);
        if (refusal is not null) return refusal;
        return OwnerId() is { } owner ? ContentSourcesController.Answer(this, await articles.ListAsync(owner, ct)) : Forbid();
    }

    [HttpPost("short-posts")]
    public IActionResult ShortPosts([FromBody] ArticleShortPostRequest? _ = null) => ContentSourcesController.Gone(this);

    /// <summary>The signed-in person, who owns the tenant and their own crawls.</summary>
    private Guid? OwnerId() =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id) ? id : null;
}
