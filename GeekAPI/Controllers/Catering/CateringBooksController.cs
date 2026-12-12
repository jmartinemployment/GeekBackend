using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>Geek-Accounting: a job's invoices, sent for a job revision and followed by its events.</summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.SalesPolicy)]
public sealed class CateringBooksController(CateringBooksService books) : ControllerBase
{
    [HttpGet("jobs/{id:guid}/books")]
    public async Task<IActionResult> ForJob(Guid id, CancellationToken ct) => ToAction(await books.ForJobAsync(id, ct));

    /// <summary>Sends the booking's invoice through its lifecycle (Sprint 4.7).</summary>
    [HttpPost("jobs/{id:guid}/books/invoice")]
    public async Task<IActionResult> SendInvoice(Guid id, CancellationToken ct) => ToAction(await books.SendInvoiceAsync(id, ct));

    /// <summary>Issues the booking's draft invoice in Geek-Accounting (Sprint 4.7).</summary>
    [HttpPost("jobs/{id:guid}/books/invoice/issue")]
    public async Task<IActionResult> IssueInvoice(Guid id, CancellationToken ct) => ToAction(await books.IssueInvoiceAsync(id, ct));

    /// <summary>The booking's Geek-Accounting documents and whether the owner's consent allows the invoice lifecycle (Sprint 4.7).</summary>
    [HttpGet("jobs/{id:guid}/books/booking")]
    public async Task<IActionResult> Booking(Guid id, CancellationToken ct) => ToAction(await books.BookingAsync(id, ct));

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "Geek-Accounting failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}
