using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

[ApiController]
[Route("repo/catering/portal")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringPortalController(ICateringPortalStore store) : ControllerBase
{
    public sealed record SeedPortalRequest(string BusinessName);

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(CancellationToken ct) =>
        ToAction(await store.GetSettingsAsync(ct));

    [HttpPut("settings")]
    public async Task<IActionResult> SaveSettings([FromBody] SaveCateringPortalSettingsCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("Portal settings are required.") : ToAction(await store.SaveSettingsAsync(command, ct));

    [HttpGet("pages")]
    public async Task<IActionResult> ListPages(CancellationToken ct) =>
        ToAction(await store.ListPagesAsync(ct));

    [HttpPost("pages")]
    public async Task<IActionResult> CreatePage([FromBody] SaveCateringPortalPageCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A portal page is required.");
        var result = await store.SavePageAsync(null, null, command, ct);
        return result.IsSuccess ? Created($"/repo/catering/portal/pages/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [HttpPut("pages/{id:guid}")]
    public async Task<IActionResult> UpdatePage(Guid id, [FromQuery] uint? version, [FromBody] SaveCateringPortalPageCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A portal page is required.") : ToAction(await store.SavePageAsync(id, version, command, ct));

    [HttpDelete("pages/{id:guid}")]
    public async Task<IActionResult> DeletePage(Guid id, CancellationToken ct) =>
        ToAction(await store.DeletePageAsync(id, ct));

    [HttpPost("seed/{businessId:guid}")]
    public async Task<IActionResult> Seed(Guid businessId, [FromBody] SeedPortalRequest? body, CancellationToken ct) =>
        ToAction(await store.SeedDefaultsAsync(businessId, body?.BusinessName ?? "Catering Portal", ct));

    [HttpGet("client-orders")]
    public async Task<IActionResult> ClientOrders([FromQuery] string customerId, CancellationToken ct) =>
        ToAction(await store.ListClientOrdersAsync(customerId, ct));

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The portal store failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}
