using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

[ApiController]
[Route("repo/catering")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringLedgerController(ICateringLedgerStore store) : ControllerBase
{
    [HttpGet("customers")]
    public async Task<IActionResult> ListCustomers([FromQuery] string? search, CancellationToken ct) => ToAction(await store.ListCustomersAsync(search, ct));

    [HttpGet("customers/{id}")]
    public async Task<IActionResult> GetCustomer(string id, CancellationToken ct) => ToAction(await store.GetCustomerAsync(id, ct));

    [HttpPut("customers/{id}/settings")]
    public async Task<IActionResult> SaveCustomerSettings(string id, [FromBody] CateringCustomerSettings? settings, CancellationToken ct)
    {
        if (settings is null) return BadRequest("The customer's settings are required.");
        return ToAction(await store.SaveCustomerSettingsAsync(id, settings, ct));
    }

    [HttpGet("legacy-people")]
    public async Task<IActionResult> LegacyPeople(CancellationToken ct) => ToAction(await store.ListLegacyPeopleAsync(ct));

    [HttpPost("legacy-people/links")]
    public async Task<IActionResult> LinkLegacy([FromBody] LinkCateringLegacyCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A link is required.");
        return ToAction(await store.LinkLegacyAsync(command, ct));
    }

    [HttpGet("jobs/{id:guid}/money")]
    public async Task<IActionResult> Money(Guid id, CancellationToken ct) => ToAction(await store.JobMoneyAsync(id, ct));

    [HttpPost("jobs/{id:guid}/payments")]
    public async Task<IActionResult> RecordPayment(Guid id, [FromBody] RecordCateringPaymentCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A payment is required.");
        var result = await store.RecordPaymentAsync(id, command, ct);
        return result.IsSuccess ? Created($"/repo/catering/payments/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [HttpGet("bookings/{bookingId:guid}/invoices")]
    public async Task<IActionResult> BookingInvoices(Guid bookingId, CancellationToken ct) => ToAction(await store.BookingInvoicesAsync(bookingId, ct));

    [HttpPost("booking-invoices")]
    public async Task<IActionResult> RecordBookingInvoice([FromBody] RecordCateringBookingInvoiceCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A document is required.") : ToAction(await store.RecordBookingInvoiceAsync(command, ct));

    [HttpPut("booking-invoices/{id:guid}")]
    public async Task<IActionResult> UpdateBookingInvoice(Guid id, [FromBody] UpdateCateringBookingInvoiceCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A change is required.") : ToAction(await store.UpdateBookingInvoiceAsync(id, command, ct));

    [HttpGet("payments/unsent")]
    public async Task<IActionResult> UnsentPayments(CancellationToken ct) => ToAction(await store.UnsentPaymentsAsync(ct));

    [HttpPut("payments/{id:guid}/books")]
    public async Task<IActionResult> SetPaymentBooks(Guid id, [FromBody] SetCateringPaymentBooksCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A receipt is required.");
        return ToAction(await store.SetPaymentBooksAsync(id, command, ct));
    }

    [HttpPost("payments/{id:guid}/void")]
    public async Task<IActionResult> VoidPayment(Guid id, [FromBody] VoidCateringPaymentCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A void reason is required.");
        return ToAction(await store.VoidPaymentAsync(id, command, ct));
    }

    [HttpGet("jobs/{id:guid}/documents")]
    public async Task<IActionResult> JobDocuments(Guid id, CancellationToken ct) =>
        ToAction(await store.ListFulfillmentDocumentsAsync(id, ct));

    [HttpGet("proposals/{id:guid}/documents")]
    public async Task<IActionResult> ProposalDocuments(Guid id, CancellationToken ct) =>
        ToAction(await store.ListProposalDocumentsAsync(id, ct));

    [HttpPost("documents")]
    public async Task<IActionResult> SaveDocument([FromBody] SaveCateringDocumentCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A document is required.");
        var result = await store.SaveDocumentAsync(command, ct);
        return result.IsSuccess ? Created($"/repo/catering/documents/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [HttpGet("documents/{id:guid}")]
    public async Task<IActionResult> GetDocument(Guid id, CancellationToken ct) => ToAction(await store.GetDocumentAsync(id, ct));

    [HttpGet("jobs/{id:guid}/books-documents")]
    public async Task<IActionResult> BooksDocuments(Guid id, CancellationToken ct) =>
        ToAction(await store.ListBooksDocumentsAsync(id, ct));

    [HttpPost("books-documents")]
    public async Task<IActionResult> SaveBooksDocument([FromBody] SaveCateringBooksDocumentCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A Geek-Accounting record is required.");
        var result = await store.SaveBooksDocumentAsync(command, ct);
        return result.IsSuccess ? Created($"/repo/catering/books-documents/{result.Value!.Id}", result.Value) : ToAction(result);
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
