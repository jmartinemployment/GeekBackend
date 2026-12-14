using System.Security.Claims;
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
[Authorize(Policy = CateringAuthConstants.SalesPolicy)]
public sealed class CateringLedgerController(
    ICateringLedgerStore store,
    CateringDocumentIssuer documents,
    CateringDeposits deposits,
    CateringNotifications? notifications = null,
    ICateringJobStore? jobs = null,
    CateringBusinessContext? active = null) : ControllerBase
{
    [HttpGet("jobs/{id:guid}/money")]
    public async Task<IActionResult> Money(Guid id, CancellationToken ct) => ToAction(await store.JobMoneyAsync(id, ct));

    // Sprint 3.7: a payment can add or clear an "owes" row on Today's action queue.
    [PublishCateringChange("JobChanged", JobIdFrom.Route, CateringLiveEvents.Today)]
    [HttpPost("jobs/{id:guid}/payments")]
    public async Task<IActionResult> RecordPayment(Guid id, [FromBody] RecordCateringPaymentCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A payment is required.");
        var result = await store.RecordPaymentAsync(id, command, ct);
        if (!result.IsSuccess) return ToAction(result);
        // P2.4: the payment is also a receipt in Geek-Accounting, applied to the job's invoice once it is issued. When that fails the
        // payment still stands; the job shows it is not in Geek-Accounting yet, with a way to send it again.
        var sent = await deposits.SendAsync(id, result.Value!.Id, skipWhenNotConnected: true, ct);
        await NotifyPaymentAsync(id, result.Value, ct);
        return Created($"/api/catering/payments/{result.Value.Id}", sent.IsSuccess ? sent.Value : result.Value);
    }

    /// <summary>Sprint 2.1: "Payment recorded" in everyone's feed, unread for all but the person who recorded it.</summary>
    private async Task NotifyPaymentAsync(Guid jobId, CateringPayment payment, CancellationToken ct)
    {
        if (notifications is null || active?.BusinessId is not { } businessId) return;
        var job = jobs is null ? null : await jobs.GetJobAsync(jobId, ct);
        var client = job is { IsSuccess: true } ? job.Value!.AccountName ?? job.Value.ContactName : null;
        var amount = (payment.AmountCents / 100m).ToString("C", System.Globalization.CultureInfo.GetCultureInfo("en-US"));
        await notifications.AddAsync(businessId, CateringNotificationTypes.PaymentRecorded, "Payment recorded",
            $"{amount} {payment.Purpose}{(client is null ? "" : $" · {client}")}", jobId, User.FindFirstValue("sub"), ct);
    }

    /// <summary>Sends a payment that has not reached Geek-Accounting again, and applies it if the job's invoice is issued (P2.4).</summary>
    [HttpPost("jobs/{id:guid}/payments/{paymentId:guid}/books")]
    public async Task<IActionResult> SendPaymentToBooks(Guid id, Guid paymentId, CancellationToken ct) =>
        ToAction(await deposits.SendAsync(id, paymentId, skipWhenNotConnected: false, ct));

    [PublishCateringChange("JobChanged", JobIdFrom.None, CateringLiveEvents.Today)]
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
        // Sprint 8.8: a staff paper for an earlier revision comes back marked "Superseded by revision N".
        var result = await documents.DownloadAsync(id, User.FindFirst("sub")?.Value, ct);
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
            CateringFailureCodes.NotConnected => StatusCode(StatusCodes.Status412PreconditionFailed, message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}
