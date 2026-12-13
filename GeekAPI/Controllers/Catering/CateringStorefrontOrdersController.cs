using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Storefront orders waiting over the auto-accept limit (blueprint Sprint 5.7). Accept confirms the order, draws its kitchen PDF and
/// emails the guest. Decline asks for a reason, cancels the order, refunds through Geek-POS every payment it took, and emails the guest
/// the reason. Both send If-Match: the job's version.
/// </summary>
[ApiController]
[Route("api/catering/jobs/{id:guid}")]
[Authorize(Policy = CateringAuthConstants.SalesPolicy)]
public sealed class CateringStorefrontOrdersController(
    ICateringJobStore jobs,
    ICateringLedgerStore ledger,
    CateringDocumentIssuer documents,
    CateringBusinessContext active,
    CateringLiveEvents live,
    CateringStorefrontCheckout storefront,
    ILogger<CateringStorefrontOrdersController> logger,
    CateringMailer? mailer = null) : ControllerBase
{
    public sealed record DeclineBody(string? Reason);

    [HttpPost("accept")]
    public async Task<IActionResult> Accept(Guid id, CancellationToken ct)
    {
        if (!TryIfMatch(out var version)) return BadRequest("If-Match is required and must be the job version.");
        var write = await jobs.AcceptStorefrontAsync(id, version, ct);
        if (Refusal(write) is { } refused) return refused;
        var job = write.Job!;
        var issued = await documents.IssueFulfillmentAsync(job.Id, ct);
        if (!issued.IsSuccess) logger.LogWarning("Storefront order {JobId} is accepted; its kitchen PDF was not stored: {Error}", job.Id, issued.Error);
        if (mailer is not null) await mailer.OrderConfirmedAsync(active.BusinessId!.Value, job, ct);
        await live.PublishAsync(active.BusinessId!.Value, "JobChanged", job.Id, CateringLiveEvents.Today, CateringLiveEvents.Kitchen);
        Response.Headers.ETag = $"\"{job.Version}\"";
        return Ok(job);
    }

    [HttpPost("decline")]
    public async Task<IActionResult> Decline(Guid id, [FromBody] DeclineBody? body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body?.Reason)) return BadRequest("Say why the order is declined; the guest is told.");
        if (!TryIfMatch(out var version)) return BadRequest("If-Match is required and must be the job version.");
        var write = await jobs.DeclineStorefrontAsync(id, version, body.Reason, ct);
        if (Refusal(write) is { } refused) return refused;
        var job = write.Job!;
        var businessId = active.BusinessId!.Value;
        // Any payment taken is refunded in full through Geek-POS.
        var unrefunded = new List<Guid>();
        if (await ledger.JobMoneyAsync(id, ct) is { IsSuccess: true } money)
        {
            foreach (var payment in money.Value!.Payments.Where(p => p.PosPaymentId is not null && p.VoidedAt is null && p.AmountCents > p.RefundedCents))
            {
                var refunded = await storefront.RefundAsync(businessId,
                    new GeekAPI.HttpClients.GeekPosPayment(payment.PosPaymentId!.Value, "captured", payment.AmountCents, payment.RefundedCents, null, payment.MethodSummary,
                        CateringPosEventTypes.ReferenceFor(id)),
                    $"Order declined: {body.Reason.Trim()}", ct);
                if (!refunded) unrefunded.Add(payment.Id);
            }
        }
        if (mailer is not null) await mailer.OrderDeclinedAsync(businessId, job, body.Reason, ct);
        await live.PublishAsync(businessId, "JobChanged", job.Id, CateringLiveEvents.Today, CateringLiveEvents.Kitchen);
        Response.Headers.ETag = $"\"{job.Version}\"";
        return unrefunded.Count == 0
            ? Ok(job)
            : StatusCode(StatusCodes.Status502BadGateway, "The order is declined. A payment could not be refunded; refund it from the job's Money tab.");
    }

    private IActionResult? Refusal(CateringJobWrite write)
    {
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Job is not null)
        {
            Response.Headers.ETag = $"\"{write.Job.Version}\"";
            return Conflict(write.Job);
        }
        if (write.IsSuccess) return null;
        var message = write.Error ?? "The order did not change.";
        return write.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }

    private bool TryIfMatch(out uint version)
    {
        version = 0;
        var raw = Request.Headers.IfMatch.ToString().Trim();
        return raw.Length > 0 && uint.TryParse(raw.Trim('"'), out version);
    }
}
