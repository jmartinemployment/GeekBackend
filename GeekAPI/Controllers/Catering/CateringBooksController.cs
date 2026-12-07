using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>Geek Accounting (AccountGo): the customer an account bills to, and the invoice sent for a job revision.</summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.ManagePolicy)]
public sealed class CateringBooksController(CateringBooksService books) : ControllerBase
{
    [HttpPost("accounts/{id:guid}/books")]
    public async Task<IActionResult> LinkAccount(Guid id, CancellationToken ct) => ToAction(await books.LinkAccountAsync(id, ct));

    [HttpGet("jobs/{id:guid}/books")]
    public async Task<IActionResult> ForJob(Guid id, CancellationToken ct) => ToAction(await books.ForJobAsync(id, ct));

    [HttpPost("jobs/{id:guid}/books/invoice")]
    public async Task<IActionResult> SendInvoice(Guid id, CancellationToken ct)
    {
        var result = await books.SendInvoiceAsync(id, ct);
        if (!result.IsSuccess) return ToAction(result);
        return Created($"/api/catering/jobs/{id}/books", result.Value);
    }

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "Geek Accounting failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}
