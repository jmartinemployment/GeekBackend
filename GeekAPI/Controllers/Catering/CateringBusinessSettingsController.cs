using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// The active business's own settings (blueprint 1.6): its name and logo (Settings › Location) and its terms and cancellation text
/// (Settings › Papers). Admins only. The logo is uploaded first through api/catering/files/uploads with purpose "logo".
/// </summary>
[ApiController]
[Route("api/catering/business/settings")]
[Authorize(Policy = CateringAuthConstants.AdminPolicy)]
public sealed class CateringBusinessSettingsController(
    ICateringBusinessStore businesses,
    CateringFileStorage storage,
    CateringBusinessContext active) : ControllerBase
{
    public sealed record BusinessSettings(string Name, string? LogoKey, string? LogoUrl, string? ProposalTerms, string AllergenList,
        CateringCharges? DefaultCharges = null);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct) => Answer(await businesses.GetAsync(active.BusinessId!.Value, ct));

    [HttpPut]
    public async Task<IActionResult> Put([FromBody] UpdateCateringBusinessCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("Settings are required.") : Answer(await businesses.UpdateSettingsAsync(active.BusinessId!.Value, command, ct));

    private IActionResult Answer(Result<CateringBusiness> result)
    {
        if (result.IsSuccess)
        {
            var b = result.Value!;
            var logoUrl = b.LogoKey is { } key && storage.IsConfigured ? storage.View(b.Id, key)?.Url : null;
            return Ok(new BusinessSettings(b.Name, b.LogoKey, logoUrl, b.ProposalTerms, b.AllergenList, b.DefaultCharges));
        }
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The catering store failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}
