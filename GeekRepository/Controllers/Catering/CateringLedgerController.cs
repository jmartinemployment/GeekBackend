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
    [HttpGet("accounts")]
    public async Task<IActionResult> ListAccounts(CancellationToken ct) => ToAction(await store.ListAccountsAsync(ct));

    [HttpGet("accounts/{id:guid}")]
    public async Task<IActionResult> GetAccount(Guid id, CancellationToken ct) => ToAction(await store.GetAccountAsync(id, ct));

    [HttpPut("accounts/{id:guid}")]
    public async Task<IActionResult> UpdateAccount(Guid id, [FromBody] UpdateCateringAccountCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("An account is required.");
        return ToAction(await store.UpdateAccountAsync(id, command, ct));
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

    [HttpPut("accounts/{id:guid}/account-go-customer")]
    public async Task<IActionResult> LinkAccountGoCustomer(Guid id, [FromBody] LinkAccountGoCustomerCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A Geek Accounting customer id is required.");
        return ToAction(await store.LinkAccountGoCustomerAsync(id, command, ct));
    }

    [HttpGet("jobs/{id:guid}/books-documents")]
    public async Task<IActionResult> BooksDocuments(Guid id, CancellationToken ct) =>
        ToAction(await store.ListBooksDocumentsAsync(id, ct));

    [HttpPost("books-documents")]
    public async Task<IActionResult> SaveBooksDocument([FromBody] SaveCateringBooksDocumentCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A Geek Accounting record is required.");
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
