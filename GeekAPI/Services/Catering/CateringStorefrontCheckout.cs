using System.Text.Json;
using GeekAPI.HttpClients;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.Services.Catering;

/// <summary>
/// What follows a storefront order once it is placed or paid (blueprint Sprint 5.6, 5.7), the same whether the guest's own capture or
/// Geek-POS's payment.captured event arrives first: the order is confirmed or waits for staff, staff hear of it, the guest gets the
/// matching email, and the kitchen PDF is drawn. When a released hold was paid into a slot that filled meanwhile, the payment is refunded
/// at once and the guest is told the next open time. House-account tokens (a guest recognized by an emailed code) are sealed here.
/// </summary>
public sealed class CateringStorefrontCheckout(
    ICateringJobStore jobs,
    ICateringMenuStore menu,
    ICateringBusinessStore businesses,
    ICateringBooksEventStore books,
    IGeekPos pos,
    CateringDocumentIssuer documents,
    CateringLiveEvents live,
    CateringSecretProtector protector,
    ILogger<CateringStorefrontCheckout> logger,
    CateringNotifications? notifications = null,
    CateringMailer? mailer = null)
{
    public const string FilledReason = "The time slot filled before the payment finished.";

    private static readonly TimeSpan HouseTokenLife = TimeSpan.FromHours(2);

    private sealed record HouseClaim(string CustomerId, string? ContactId, string Name, DateTime ExpiresAt);

    /// <summary>The payment for storefront order <paramref name="jobId"/> was captured: settle it, or refund it when its slot filled.</summary>
    public async Task<Result<CateringStorefrontOrder>> SettlePaidAsync(Guid businessId, Guid jobId, GeekPosPayment? payment, CancellationToken ct)
    {
        var confirmed = await jobs.ConfirmStorefrontPaymentAsync(jobId, ct);
        if (!confirmed.IsSuccess) return confirmed;
        var order = confirmed.Value!;
        if (order.Outcome == CateringStorefrontOutcomes.Full && payment is not null)
        {
            await RefundAsync(businessId, payment, FilledReason, ct);
            await live.PublishAsync(businessId, "PosChanged", jobId, CateringLiveEvents.Today);
            return confirmed;
        }
        if (order.Settled) await AnnounceAsync(businessId, order, ct);
        return confirmed;
    }

    /// <summary>
    /// Staff hear of a settled order, the guest gets its email, and a confirmed one's kitchen PDF is drawn. A waiting order's PDF is
    /// drawn when staff accept it.
    /// </summary>
    public async Task AnnounceAsync(Guid businessId, CateringStorefrontOrder order, CancellationToken ct)
    {
        if (order.Job is not { } job) return;
        var who = job.ContactName ?? job.AccountName ?? "guest";
        var waiting = order.Outcome == CateringStorefrontOutcomes.Waiting;
        if (notifications is not null)
            await notifications.AddAsync(businessId,
                waiting ? CateringNotificationTypes.StorefrontWaiting : CateringNotificationTypes.StorefrontOrder,
                waiting ? "Storefront order waiting: accept or decline" : "Storefront order placed",
                $"{job.GuestCount} guests · {who}", job.Id, null, ct);
        if (mailer is not null)
        {
            if (waiting)
            {
                var reply = await ReplyTimeAsync(job.LocationId, ct);
                await mailer.OrderReceivedAsync(businessId, job, CateringStorefront.NextStep(CateringStorefrontOutcomes.Waiting, reply), ct);
            }
            else
            {
                await mailer.OrderConfirmedAsync(businessId, job, ct);
            }
        }
        if (!waiting)
        {
            var issued = await documents.IssueFulfillmentAsync(job.Id, ct);
            if (!issued.IsSuccess) logger.LogWarning("Storefront order {JobId} is in; its kitchen PDF was not stored: {Error}", job.Id, issued.Error);
        }
        await live.PublishAsync(businessId, "JobChanged", job.Id, CateringLiveEvents.Today, CateringLiveEvents.Kitchen);
    }

    /// <summary>Refunds a storefront payment in full through Geek-POS and records the refund as its event would.</summary>
    public async Task<bool> RefundAsync(Guid businessId, GeekPosPayment payment, string reason, CancellationToken ct)
    {
        var business = await businesses.GetAsync(businessId, ct);
        if (business.Value?.Payments is not { } link)
        {
            logger.LogError("Storefront payment {PaymentId} must be refunded, but business {BusinessId} has no payments link.", payment.PaymentId, businessId);
            return false;
        }
        var refunded = await pos.RefundAsync(link.MerchantId, payment.PaymentId, null, reason, $"storefront-refund-{payment.PaymentId:N}", ct);
        if (!refunded.IsSuccess)
        {
            logger.LogError("Storefront payment {PaymentId} could not be refunded: {Error}", payment.PaymentId, refunded.Error);
            return false;
        }
        var p = refunded.Value!;
        await books.ApplyPosEventAsync(new CateringPosEvent($"local-{CateringPosEventTypes.PaymentRefunded}-{p.PaymentId:N}-{p.RefundedMinor}",
            CateringPosEventTypes.PaymentRefunded, JsonSerializer.SerializeToElement(new
            {
                paymentId = p.PaymentId, reference = p.Reference, amountMinor = p.AmountMinor, refundedMinor = p.RefundedMinor, feeMinor = p.FeeMinor,
                methodSummary = p.MethodSummary,
            })), ct);
        return true;
    }

    /// <summary>A sealed, two-hour proof that the guest is this house account (by the code emailed to it).</summary>
    public string? HouseToken(Guid businessId, CateringHouseAccount account) =>
        protector.IsConfigured
            ? protector.Seal(businessId, JsonSerializer.Serialize(new HouseClaim(account.CustomerId, account.ContactId, account.Name, DateTime.UtcNow.Add(HouseTokenLife))))
            : null;

    /// <summary>The house account a token proves, while it lasts; null otherwise.</summary>
    public (string CustomerId, string? ContactId)? HouseAccountOf(Guid businessId, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || protector.Open(businessId, token) is not { } json) return null;
        try
        {
            var claim = JsonSerializer.Deserialize<HouseClaim>(json);
            return claim is not null && claim.ExpiresAt > DateTime.UtcNow ? (claim.CustomerId, claim.ContactId) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The location's own reply promise ("2 hours"), which "We'll confirm by phone within …" uses; null promises no time.</summary>
    public async Task<string?> ReplyTimeAsync(Guid locationId, CancellationToken ct) =>
        (await menu.ListLocationsAsync(ct)).Value?.FirstOrDefault(l => l.Id == locationId)?.QuoteReplyTime;
}
