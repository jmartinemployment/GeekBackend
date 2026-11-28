using GeekAPI.Auth;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Social;

[ApiController]
[Route("api/social/content")]
[Authorize(Policy = GeekSocialAuthConstants.ManagePolicy)]
public sealed class ContentProfileController(IContentProfileStore content, ISocialStore social) : ControllerBase
{
    [HttpGet("profile")]
    public async Task<IActionResult> GetProfile(CancellationToken ct) => await AnswerProfile(ct, () => content.GetProfileAsync(_tenant, ct));
    [HttpPut("profile")]
    public async Task<IActionResult> SaveProfile([FromBody] SaveContentProfileCommand command, CancellationToken ct) => await AnswerProfile(ct, () => content.SaveProfileAsync(_tenant, command, ct));
    [HttpGet("ctas")]
    public async Task<IActionResult> ListCtas(CancellationToken ct) => await AnswerProfile(ct, () => content.ListCtasAsync(_tenant, ct));
    [HttpPost("ctas")]
    public async Task<IActionResult> CreateCta([FromBody] CreateContentCallToActionCommand command, CancellationToken ct) => await AnswerProfile(ct, () => content.CreateCtaAsync(_tenant, command, ct));
    private Guid _tenant;
    private async Task<IActionResult> AnswerProfile<T>(CancellationToken ct, Func<Task<GeekApplication.Results.Result<T>>> work)
    {
        var (tenant, refusal) = await ContentSourcesController.TenantAsync(this, social, ct); if (refusal is not null) return refusal; _tenant = tenant;
        var result = await work(); return result.IsSuccess ? Ok(result.Value) : BadRequest(new { error = result.Error, code = result.ErrorCode });
    }
}
