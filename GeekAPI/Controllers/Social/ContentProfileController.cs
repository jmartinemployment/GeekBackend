using GeekAPI.Auth;
using GeekApplication.Models.Social;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Social;

/// <summary>
/// Legacy GeekSocial v1 business profile and CTA routes, retired (410 Gone) in favor of workspace Brand Brain
/// (/api/workspace/brand).
/// </summary>
[ApiController]
[Route("api/social/content")]
[Authorize(Policy = GeekSocialAuthConstants.ManagePolicy)]
public sealed class ContentProfileController : ControllerBase
{
    [HttpGet("profile")]
    public IActionResult GetProfile() => ContentSourcesController.Gone(this);

    [HttpPut("profile")]
    public IActionResult SaveProfile([FromBody] SaveContentProfileCommand? _ = null) => ContentSourcesController.Gone(this);

    [HttpGet("ctas")]
    public IActionResult ListCtas() => ContentSourcesController.Gone(this);

    [HttpPost("ctas")]
    public IActionResult CreateCta([FromBody] CreateContentCallToActionCommand? _ = null) => ContentSourcesController.Gone(this);
}
