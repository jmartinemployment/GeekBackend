using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

/// <summary>repo/catering/books — the event-fed copy of the active business's Geek-Accounting records (Track P2.2).</summary>
[ApiController]
[Route("repo/catering/books")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringBooksEventsController(ICateringBooksEventStore store) : ControllerBase
{
    [HttpPost("events")]
    public async Task<IActionResult> Apply([FromBody] CateringBooksEvent? booksEvent, CancellationToken ct) =>
        booksEvent is null ? BadRequest("An event is required.") : ToAction(await store.ApplyAsync(booksEvent, ct));

    [HttpPost("pos-events")]
    public async Task<IActionResult> ApplyPos([FromBody] CateringPosEvent? posEvent, CancellationToken ct) =>
        posEvent is null ? BadRequest("An event is required.") : ToAction(await store.ApplyPosEventAsync(posEvent, ct));

    [HttpPut("customers")]
    public async Task<IActionResult> SeedCustomer([FromBody] SeedBooksCustomerCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A customer is required.");
        return ToAction(await store.SeedCustomerAsync(command, ct));
    }

    [HttpPut("taxes")]
    public async Task<IActionResult> SeedTaxes([FromBody] List<CateringBooksTax>? taxes, CancellationToken ct) =>
        taxes is null ? BadRequest("Taxes are required.") : ToAction(await store.SeedTaxesAsync(taxes, ct));

    [HttpGet("tax-categories")]
    public async Task<IActionResult> TaxSettings(CancellationToken ct) => ToAction(await store.TaxSettingsAsync(ct));

    [HttpPut("tax-categories")]
    public async Task<IActionResult> SetTaxCategory([FromBody] SetCateringTaxCategoryCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A category is required.") : ToAction(await store.SetTaxCategoryAsync(command, ct));

    [HttpGet("jobs/{id:guid}/invoices")]
    public async Task<IActionResult> JobInvoices(Guid id, CancellationToken ct) => ToAction(await store.JobInvoicesAsync(id, ct));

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
