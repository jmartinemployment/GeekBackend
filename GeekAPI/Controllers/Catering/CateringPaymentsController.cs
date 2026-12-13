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
/// Settings › Payments (Track P3.3): a business connects to Geek-POS, the payments service. The first step is the business's owner
/// approving Geek-Cater in Geek-POS (choosing or creating the merchant); the second is connecting the merchant's own PayPal account.
/// Both happen in other tabs; the step turns done when Geek-POS says merchant.onboarded.
/// </summary>
[ApiController]
[Route("api/catering/payments")]
public sealed class CateringPaymentsController(
    ICateringBusinessStore businesses,
    IGeekPos pos,
    CateringBusinessContext active,
    CateringLiveEvents live,
    TimeProvider clock) : ControllerBase
{
    public sealed record ConnectBody(string? ReturnUrl);

    public sealed record PaymentsStatus(bool Configured, bool Connected, Guid? MerchantId, string? Status, string? Detail, bool Ready);

    public sealed record ConnectAnswer(string? RedirectUrl, PaymentsStatus Status);

    [HttpGet]
    [Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var business = await businesses.GetAsync(active.BusinessId!.Value, ct);
        return business.IsSuccess ? Ok(Status(business.Value!)) : StatusCode(StatusCodes.Status503ServiceUnavailable, business.Error);
    }

    /// <summary>
    /// The next step to connect payments: approving Geek-Cater in Geek-POS while there is no merchant, else connecting the PayPal
    /// account. Answers where to send the admin; null when payments are already ready.
    /// </summary>
    [HttpPost("connect")]
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    public async Task<IActionResult> Connect([FromBody] ConnectBody? body, CancellationToken ct)
    {
        if (!pos.IsConfigured) return StatusCode(StatusCodes.Status503ServiceUnavailable, "Payments are not set up on GeekAPI.");
        if (!Uri.TryCreate(body?.ReturnUrl, UriKind.Absolute, out var back)) return BadRequest("Give the Settings address to come back to.");
        var businessId = active.BusinessId!.Value;
        var read = await businesses.GetAsync(businessId, ct);
        if (!read.IsSuccess) return StatusCode(StatusCodes.Status503ServiceUnavailable, read.Error);
        var business = read.Value!;

        if (business.Payments is null)
        {
            // Approved already (the owner came back from Geek-POS)? Then keep the merchant and go on to PayPal.
            var bound = await pos.GetBindingAsync(businessId, ct);
            if (!bound.IsSuccess) return Refused(bound.Error, bound.ErrorCode);
            if (bound.Value is not Guid merchant)
            {
                var started = await pos.StartBindingAsync(businessId, business.Name, back.ToString(), ct);
                return started.IsSuccess ? Ok(new ConnectAnswer(started.Value!.ApproveUrl, Status(business))) : Refused(started.Error, started.ErrorCode);
            }
            var saved = await businesses.SetPaymentsLinkAsync(businessId, new CateringPaymentsLink(merchant, "pending", "Connect the PayPal account.", clock.GetUtcNow().UtcDateTime), ct);
            if (!saved.IsSuccess) return Refused(saved.Error, saved.ErrorCode);
            business = saved.Value!;
        }
        if (business.Payments!.Ready) return Ok(new ConnectAnswer(null, Status(business)));

        var link = await pos.StartOnboardingAsync(business.Payments.MerchantId, back.ToString(), ct);
        if (link.IsSuccess) return Ok(new ConnectAnswer(link.Value, Status(business)));
        if (link.ErrorCode == CateringFailureCodes.Conflict) return await Refresh(ct); // already connected at Geek-POS
        if (link.ErrorCode == CateringFailureCodes.NotConnected)
        {
            // The owner revoked Geek-Cater in Geek-POS: forget the merchant, so the next connect asks again.
            await businesses.SetPaymentsLinkAsync(businessId, null, ct);
            return Conflict("Geek-POS no longer lets Geek-Cater take payments for this business. Connect payments again.");
        }
        return Refused(link.Error, link.ErrorCode);
    }

    /// <summary>Reads where the payment account stands at Geek-POS (when the admin comes back, or asks).</summary>
    [HttpPost("refresh")]
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    public async Task<IActionResult> Refresh(CancellationToken ct)
    {
        var businessId = active.BusinessId!.Value;
        var read = await businesses.GetAsync(businessId, ct);
        if (!read.IsSuccess) return StatusCode(StatusCodes.Status503ServiceUnavailable, read.Error);
        var link = read.Value!.Payments;
        if (link is null)
        {
            var bound = await pos.GetBindingAsync(businessId, ct);
            if (!bound.IsSuccess) return Refused(bound.Error, bound.ErrorCode);
            if (bound.Value is not Guid merchant) return Ok(Status(read.Value));
            link = new CateringPaymentsLink(merchant, "pending", "Connect the PayPal account.", clock.GetUtcNow().UtcDateTime);
        }
        var accounts = await pos.AccountsAsync(link.MerchantId, ct);
        if (!accounts.IsSuccess)
        {
            if (accounts.ErrorCode == CateringFailureCodes.NotConnected) await businesses.SetPaymentsLinkAsync(businessId, null, ct);
            return Refused(accounts.Error, accounts.ErrorCode);
        }
        var account = accounts.Value!.FirstOrDefault(a => a.Status == CateringPaymentsLink.Onboarded) ?? accounts.Value!.FirstOrDefault();
        var saved = await businesses.SetPaymentsLinkAsync(businessId,
            link with { Status = account?.Status ?? "pending", Detail = account?.Detail ?? "Connect the PayPal account." }, ct);
        if (!saved.IsSuccess) return Refused(saved.Error, saved.ErrorCode);
        await live.PublishAsync(businessId, "PaymentsChanged", null, CateringLiveEvents.Today);
        return Ok(Status(saved.Value!));
    }

    /// <summary>Forgets the merchant here. Geek-Cater's access is revoked by the owner in Geek-POS, on the merchant's page.</summary>
    [HttpDelete]
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    public async Task<IActionResult> Disconnect(CancellationToken ct)
    {
        var saved = await businesses.SetPaymentsLinkAsync(active.BusinessId!.Value, null, ct);
        return saved.IsSuccess ? Ok(Status(saved.Value!)) : Refused(saved.Error, saved.ErrorCode);
    }

    private PaymentsStatus Status(CateringBusiness b) =>
        new(pos.IsConfigured, b.Payments is not null, b.Payments?.MerchantId, b.Payments?.Status, b.Payments?.Detail, b.Payments?.Ready ?? false);

    private ObjectResult Refused(string? error, string? code) => StatusCode(code switch
    {
        CateringFailureCodes.InvalidRequest => StatusCodes.Status400BadRequest,
        CateringFailureCodes.NotFound => StatusCodes.Status404NotFound,
        CateringFailureCodes.Conflict or CateringFailureCodes.NotConnected => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status503ServiceUnavailable,
    }, error);
}

/// <summary>
/// Where Geek-POS delivers its events (Track P3.4): one CloudEvent per request, signed per Standard Webhooks with Geek-Cater's own
/// Geek-POS secret. The event names the business (businessRef) and must come from that business's own merchant. A duplicate is
/// acknowledged and changes nothing; a new one is applied and pushed to the business's open screens.
/// </summary>
[ApiController]
[Route("api/catering/pos/events")]
[AllowAnonymous]
public sealed class CateringPosEventsController(
    GeekPosSettings settings,
    ICateringBusinessStore businesses,
    ICateringBooksEventStore books,
    CateringLiveEvents live,
    CateringBusinessContext active,
    TimeProvider clock,
    ILogger<CateringPosEventsController> logger,
    CateringMailer? mailer = null,
    ICateringJobStore? jobs = null,
    CateringStorefrontCheckout? storefront = null,
    CateringProposalEvents? proposals = null) : ControllerBase
{
    private const int MaxBody = 256 * 1024;

    [HttpPost]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        string body;
        using (var reader = new StreamReader(Request.Body))
        {
            var buffer = new char[MaxBody + 1];
            var read = await reader.ReadBlockAsync(buffer, ct);
            if (read > MaxBody) return StatusCode(StatusCodes.Status413PayloadTooLarge, "The event is too large.");
            body = new string(buffer, 0, read);
        }
        var id = Request.Headers["webhook-id"].ToString();
        if (settings.WebhookSecret is null
            || !CateringWebhookSignature.Verify(settings.WebhookSecret, id, Request.Headers["webhook-timestamp"], Request.Headers["webhook-signature"], body, clock.GetUtcNow()))
            return Unauthorized();

        CateringPosEvent posEvent;
        Guid businessId;
        Guid? merchantId;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var data = root.GetProperty("data");
            if (root.GetProperty("id").GetString() != id || root.GetProperty("source").GetString() != "geek-pos") return Unauthorized();
            businessId = Guid.Parse(data.GetProperty("businessRef").GetString()!);
            merchantId = data.TryGetProperty("merchantId", out var m) && m.ValueKind == JsonValueKind.String ? Guid.Parse(m.GetString()!) : null;
            posEvent = new CateringPosEvent(id, root.GetProperty("type").GetString()!, data.Clone());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentNullException)
        {
            return BadRequest("That is not a Geek-POS CloudEvent.");
        }

        var business = await businesses.GetAsync(businessId, ct);
        if (!business.IsSuccess)
            return business.ErrorCode == CateringFailureCodes.NotFound ? NoContent() : StatusCode(StatusCodes.Status503ServiceUnavailable);
        // Only the merchant this business takes payments as speaks for it.
        if (business.Value!.Payments is not { } link || link.MerchantId != merchantId)
        {
            logger.LogWarning("Geek-POS event {EventId} names business {BusinessId} for another merchant; ignored.", id, businessId);
            return NoContent();
        }

        active.BusinessId = businessId;
        var applied = await books.ApplyPosEventAsync(posEvent, ct);
        if (!applied.IsSuccess)
            return applied.ErrorCode == CateringFailureCodes.InvalidRequest ? NoContent() : StatusCode(StatusCodes.Status503ServiceUnavailable, "Send it again.");
        if (!applied.Value!.Duplicate)
        {
            await live.PublishAsync(businessId, posEvent.Type == CateringPosEventTypes.MerchantOnboarded ? "PaymentsChanged" : "PosChanged", null, CateringLiveEvents.Today);
            foreach (var job in applied.Value.JobIds) await live.PublishAsync(businessId, "PosChanged", job, CateringLiveEvents.Today);
            // Sprint 5.6: a storefront order paid while its guest was away from checkout settles here the same way: confirmed, waiting, or
            // refunded when its slot filled.
            if (posEvent.Type == CateringPosEventTypes.PaymentCaptured && storefront is not null && jobs is not null && applied.Value.JobIds.Count > 0
                && await jobs.GetJobAsync(applied.Value.JobIds[0], ct) is { IsSuccess: true, Value.Storefront: not null }
                && PaymentOf(posEvent.Data) is { } paid)
                await storefront.SettlePaidAsync(businessId, applied.Value.JobIds[0], paid, ct);
            // Sprint 6.9: a deposit on an accepted proposal that cleared after the client left the page confirms the booking here.
            if (posEvent.Type == CateringPosEventTypes.PaymentCaptured && proposals is not null && jobs is not null && applied.Value.JobIds.Count > 0
                && await jobs.GetJobAsync(applied.Value.JobIds[0], ct) is { IsSuccess: true, Value: { Channel: CateringChannels.Proposal, Status: CateringJobStatuses.Draft } })
                await proposals.DepositPaidAsync(businessId, applied.Value.JobIds[0], ct);
            // Track P4: the guest's receipt, once, when this event (not the capture's own answer) recorded the payment.
            if (posEvent.Type == CateringPosEventTypes.PaymentCaptured && mailer is not null && applied.Value.JobIds.Count > 0
                && posEvent.Data.TryGetProperty("amountMinor", out var amount) && amount.TryGetInt64(out var minor))
                await mailer.ReceiptAsync(businessId, applied.Value.JobIds[0], (int)minor,
                    posEvent.Data.TryGetProperty("methodSummary", out var method) ? method.GetString() : null, ct);
        }
        return NoContent();
    }

    /// <summary>The payment a payment.* event carries, as Geek-POS answers it.</summary>
    private static GeekPosPayment? PaymentOf(JsonElement data)
    {
        static long Long(JsonElement d, string name) => d.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
        static string? Str(JsonElement d, string name) => d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return Guid.TryParse(Str(data, "paymentId"), out var id)
            ? new GeekPosPayment(id, "captured", Long(data, "amountMinor"), Long(data, "refundedMinor"),
                data.TryGetProperty("feeMinor", out var f) && f.TryGetInt64(out var fee) ? fee : null, Str(data, "methodSummary"), Str(data, "reference") ?? "")
            : null;
    }
}
