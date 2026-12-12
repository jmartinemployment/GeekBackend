using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.HttpClients;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Taking and refunding money through Geek-POS (Track P3.6, P3.7). Card numbers never reach GeekAPI or Geek-POS: staff type them into
/// PayPal's hosted card fields, which approve the order GeekAPI created; GeekAPI then captures it. Each capture names the job, and the
/// client and invoice in Geek-Accounting, so Geek-POS settles it there. The payment shows Paid (settling) at once.
/// </summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.SalesPolicy)]
public sealed class CateringPosPaymentsController(
    ICateringBusinessStore businesses,
    ICateringJobStore jobs,
    ICateringLedgerStore ledger,
    ICateringBooksEventStore books,
    IGeekPos pos,
    CateringBusinessContext active,
    CateringLiveEvents live,
    CateringMailer? mailer = null) : ControllerBase
{
    public sealed record CheckoutBody(int AmountCents, string? Note);
    public sealed record RefundBody(int? AmountCents, string? Reason);

    /// <summary>A checkout for the job: by default the next amount due on its booking's schedule.</summary>
    [HttpPost("jobs/{id:guid}/pos/checkout")]
    public async Task<IActionResult> Checkout(Guid id, [FromBody] CheckoutBody? body, CancellationToken ct)
    {
        var (merchant, refusal) = await MerchantAsync(ct);
        if (refusal is not null) return refusal;
        var job = await jobs.GetJobAsync(id, ct);
        if (!job.IsSuccess || job.Value is null) return NotFound("That job does not exist.");
        var amount = body?.AmountCents ?? 0;
        if (amount <= 0 && job.Value.BookingId is Guid bookingId && await jobs.ScheduleAsync(bookingId, ct) is { IsSuccess: true } schedule)
            amount = schedule.Value!.Installments.Where(i => i.AmountCents > i.PaidCents).Select(i => i.AmountCents - i.PaidCents).FirstOrDefault();
        if (amount <= 0) return BadRequest("Nothing is due on this booking; name the amount to take.");

        // Settled in Geek-Accounting against the booking's open invoice when there is one, else as a customer advance.
        string? invoiceId = null;
        if (job.Value.BookingId is Guid booking && await ledger.BookingInvoicesAsync(booking, ct) is { IsSuccess: true } docs)
            invoiceId = docs.Value!.LastOrDefault(d => d.Kind == CateringInvoiceKinds.Invoice && d.VoidedAt is null)?.AccountGoId;
        var checkout = await pos.CreateCheckoutAsync(merchant!.MerchantId, amount, CateringPosEventTypes.ReferenceFor(id),
            string.IsNullOrWhiteSpace(body?.Note) ? $"Catering job {id.ToString()[..8]}" : body.Note.Trim(),
            job.Value.CustomerId, invoiceId, $"checkout-{id:N}-{Guid.NewGuid():N}", ct);
        return checkout.IsSuccess ? Ok(checkout.Value) : Refused(checkout.Error, checkout.ErrorCode);
    }

    /// <summary>The buyer's card was approved in PayPal's fields: capture it, and show it on the booking at once.</summary>
    [HttpPost("jobs/{id:guid}/pos/sessions/{sessionId:guid}/capture")]
    public async Task<IActionResult> Capture(Guid id, Guid sessionId, CancellationToken ct)
    {
        var (merchant, refusal) = await MerchantAsync(ct);
        if (refusal is not null) return refusal;
        var captured = await pos.CaptureAsync(merchant!.MerchantId, sessionId, $"capture-{sessionId:N}", ct);
        if (!captured.IsSuccess) return Refused(captured.Error, captured.ErrorCode);
        if (captured.Value!.Status != "pending"
            && await ApplyAsync(CateringPosEventTypes.PaymentCaptured, captured.Value, ct) is { IsSuccess: true } applied && applied.Value!.JobIds.Count > 0
            && mailer is not null)
            await mailer.ReceiptAsync(active.BusinessId!.Value, id, (int)captured.Value.AmountMinor, captured.Value.MethodSummary, ct);
        await live.PublishAsync(active.BusinessId!.Value, "PosChanged", id, CateringLiveEvents.Today);
        return Ok(captured.Value);
    }

    /// <summary>P3.6: refunds a payment taken through Geek-POS, in full or part, with a reason. A captured payment is never voided.</summary>
    [HttpPost("jobs/{id:guid}/payments/{paymentId:guid}/refund")]
    public async Task<IActionResult> Refund(Guid id, Guid paymentId, [FromBody] RefundBody? body, CancellationToken ct)
    {
        var (merchant, refusal) = await MerchantAsync(ct);
        if (refusal is not null) return refusal;
        if (string.IsNullOrWhiteSpace(body?.Reason)) return BadRequest("Say why the payment is refunded.");
        var money = await ledger.JobMoneyAsync(id, ct);
        var payment = money.IsSuccess ? money.Value!.Payments.FirstOrDefault(p => p.Id == paymentId) : null;
        if (payment?.PosPaymentId is not Guid posPayment) return NotFound("That is not a card or PayPal payment of this job.");
        var refunded = await pos.RefundAsync(merchant!.MerchantId, posPayment, body.AmountCents, body.Reason.Trim(), $"refund-{paymentId:N}-{Guid.NewGuid():N}", ct);
        if (!refunded.IsSuccess) return Refused(refunded.Error, refunded.ErrorCode);
        await ApplyAsync(CateringPosEventTypes.PaymentRefunded, refunded.Value!, ct);
        await live.PublishAsync(active.BusinessId!.Value, "PosChanged", id, CateringLiveEvents.Today);
        return Ok(refunded.Value);
    }

    /// <summary>Applies what Geek-POS answered as its event would; the event itself then arrives as a duplicate and changes nothing.</summary>
    private Task<Result<CateringBooksEventResult>> ApplyAsync(string type, GeekPosPayment p, CancellationToken ct) =>
        books.ApplyPosEventAsync(new CateringPosEvent($"local-{type}-{p.PaymentId:N}-{p.RefundedMinor}", type, JsonSerializer.SerializeToElement(new
        {
            paymentId = p.PaymentId, reference = p.Reference, amountMinor = p.AmountMinor, refundedMinor = p.RefundedMinor, feeMinor = p.FeeMinor,
            methodSummary = p.MethodSummary,
        })), ct);

    private async Task<(CateringPaymentsLink?, IActionResult?)> MerchantAsync(CancellationToken ct)
    {
        if (!pos.IsConfigured) return (null, StatusCode(StatusCodes.Status503ServiceUnavailable, "Payments are not set up on GeekAPI."));
        var business = await businesses.GetAsync(active.BusinessId!.Value, ct);
        if (!business.IsSuccess) return (null, StatusCode(StatusCodes.Status503ServiceUnavailable, business.Error));
        if (business.Value!.Payments is not { Ready: true } link)
            return (null, Conflict("Connect payments in Settings › Payments before taking card or PayPal payments."));
        return (link, null);
    }

    private ObjectResult Refused(string? error, string? code) => StatusCode(code switch
    {
        CateringFailureCodes.InvalidRequest => StatusCodes.Status400BadRequest,
        CateringFailureCodes.NotFound => StatusCodes.Status404NotFound,
        CateringFailureCodes.Conflict or CateringFailureCodes.NotConnected => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status502BadGateway,
    }, error);
}
