using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.ManagePolicy)]
public sealed class CateringLedgerController(ICateringLedgerStore store, CateringDocumentIssuer documents) : ControllerBase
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
        if (!result.IsSuccess) return ToAction(result);
        return Created($"/api/catering/payments/{result.Value!.Id}", result.Value);
    }

    [HttpPost("payments/{id:guid}/void")]
    public async Task<IActionResult> VoidPayment(Guid id, [FromBody] VoidCateringPaymentCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A void reason is required.");
        return ToAction(await store.VoidPaymentAsync(id, command, ct));
    }

    [HttpGet("proposals/{id:guid}/documents")]
    public async Task<IActionResult> ProposalDocuments(Guid id, CancellationToken ct) =>
        ToAction(await store.ListProposalDocumentsAsync(id, ct));

    [HttpGet("jobs/{id:guid}/documents")]
    public async Task<IActionResult> JobDocuments(Guid id, CancellationToken ct) =>
        ToAction(await store.ListFulfillmentDocumentsAsync(id, ct));

    [HttpPost("jobs/{id:guid}/documents")]
    public async Task<IActionResult> IssueJobDocuments(Guid id, CancellationToken ct)
    {
        var issued = await documents.IssueFulfillmentAsync(id, ct);
        return issued.IsSuccess ? Ok(issued.Value) : ToAction(issued);
    }

    [HttpGet("documents/{id:guid}")]
    public async Task<IActionResult> Download(Guid id, CancellationToken ct)
    {
        var result = await store.GetDocumentAsync(id, ct);
        if (!result.IsSuccess || result.Value is null) return ToAction(result);
        return File(result.Value.Pdf, "application/pdf", $"{result.Value.Kind}-revision-{result.Value.Revision}.pdf");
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
