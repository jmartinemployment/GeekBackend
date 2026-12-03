using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Guest order, guest quote, and the proposal link. No catering.manage session.
/// The store is still GeekRepository. Staff routes stay on the authorized controllers.
/// </summary>
[ApiController]
[Route("api/catering/public")]
[AllowAnonymous]
public sealed class CateringPublicController(ICateringMenuStore menu, ICateringJobStore jobs, CateringDocumentIssuer documents) : ControllerBase
{
    [HttpGet("zones")]
    public async Task<IActionResult> Zones(CancellationToken ct)
    {
        var location = await OnlyLocationAsync(ct);
        if (location.Error is not null) return location.Error;
        return ToAction(await menu.ListZonesAsync(location.Id, ct));
    }

    [HttpGet("menu")]
    public async Task<IActionResult> Menu(CancellationToken ct)
    {
        var location = await OnlyLocationAsync(ct);
        if (location.Error is not null) return location.Error;
        return ToAction(await menu.ListItemsAsync(location.Id, ct));
    }

    [HttpPost("orders")]
    public async Task<IActionResult> Order([FromBody] CateringEventCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("An order is required.");
        var location = await OnlyLocationAsync(ct);
        if (location.Error is not null) return location.Error;
        var result = await jobs.CreateStorefrontJobAsync(command with { LocationId = location.Id }, ct);
        if (!result.IsSuccess) return ToAction(result);
        var issued = await documents.IssueFulfillmentAsync(result.Value!.Id, ct);
        if (!issued.IsSuccess)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, $"The order is saved. The PDF was not stored. {issued.Error}");
        return Created($"/api/catering/public/orders/{result.Value.Id}", result.Value);
    }

    [HttpPost("quotes")]
    public async Task<IActionResult> Quote([FromBody] CateringEventCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A quote is required.");
        var location = await OnlyLocationAsync(ct);
        if (location.Error is not null) return location.Error;
        var result = await jobs.CreateQuoteAsync(command with { LocationId = location.Id }, ct);
        if (!result.IsSuccess) return ToAction(result);
        var issued = await documents.IssueProposalAsync(result.Value!.Id, ct);
        if (!issued.IsSuccess)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, $"The quote is saved. The proposal PDF was not stored. {issued.Error}");
        return Created($"/api/catering/public/quotes/{result.Value.Id}", result.Value);
    }

    [HttpGet("proposals/{token}")]
    public async Task<IActionResult> Open(string token, CancellationToken ct)
    {
        var result = await jobs.OpenProposalAsync(token, ct);
        if (result.IsSuccess) Response.Headers.ETag = $"\"{result.Value!.BookingVersion}\"";
        return ToAction(result);
    }

    [HttpPost("proposals/{token}/accept")]
    public async Task<IActionResult> Accept(string token, CancellationToken ct)
    {
        if (!uint.TryParse(Request.Headers.IfMatch.ToString().Trim().Trim('"'), out var version))
            return BadRequest("If-Match is required and must be the booking version.");
        var write = await jobs.AcceptProposalAsync(token, version, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Current is not null)
        {
            Response.Headers.ETag = $"\"{write.Current.BookingVersion}\"";
            return Conflict(write.Current);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? "The proposal was not accepted.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        var issued = await documents.IssueFulfillmentAsync(write.Job!.Id, ct);
        if (!issued.IsSuccess)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, $"The proposal is accepted. The PDF was not stored. {issued.Error}");
        return Created($"/api/catering/jobs/{write.Job.Id}", write.Job);
    }

    private async Task<(Guid Id, IActionResult? Error)> OnlyLocationAsync(CancellationToken ct)
    {
        var locations = await menu.ListLocationsAsync(ct);
        if (!locations.IsSuccess)
            return (Guid.Empty, ToAction(locations));
        if (locations.Value is not { Count: 1 })
            return (Guid.Empty, StatusCode(StatusCodes.Status503ServiceUnavailable, "Catering does not have exactly one location."));
        return (locations.Value[0].Id, null);
    }

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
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
