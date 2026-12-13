using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;

namespace GeekAPI.Services.Catering;

/// <summary>
/// What happens around the proposal page (Sprint 6): staff hear of the first open, a change request, an acceptance and a paid deposit;
/// Today updates without a reload; the acceptance copy is drawn; a paid deposit confirms the booking. Nothing here fails the client's
/// own action: a notice that cannot be written is logged.
/// </summary>
public sealed class CateringProposalEvents(
    ICateringJobStore jobs,
    CateringDocumentIssuer documents,
    CateringLiveEvents live,
    ILogger<CateringProposalEvents> logger,
    CateringNotifications? notifications = null,
    CateringMailer? mailer = null)
{
    /// <summary>6.1: "Viewed" on the quote, and a notification.</summary>
    public async Task ViewedAsync(Guid businessId, CateringProposalPageView page, CancellationToken ct)
    {
        var who = await ClientOfAsync(page.LeadId, ct);
        var versions = page.Options.Count == 1 ? $"version {page.Options[0].Proposal.VersionNumber}" : $"{page.Options.Count} options";
        if (notifications is not null)
            await notifications.AddAsync(businessId, CateringNotificationTypes.ProposalViewed, "Proposal viewed", $"{who} · {versions}", null, null, ct, page.LeadId);
        await live.PublishAsync(businessId, "QuoteChanged", null, CateringLiveEvents.Today);
    }

    /// <summary>6.4: the request on Activity, in Notifications, and on an open Today.</summary>
    public async Task ChangeRequestedAsync(Guid businessId, CateringChangeRequest change, CancellationToken ct)
    {
        var who = await ClientOfAsync(change.LeadId, ct) ?? change.Name;
        if (notifications is not null)
            await notifications.AddAsync(businessId, CateringNotificationTypes.ProposalChangeRequested, "Change requested",
                $"{who} · \"{Short(change.Body)}\"", null, null, ct, change.LeadId);
        await live.PublishAsync(businessId, "QuoteChanged", null, CateringLiveEvents.Today);
    }

    /// <summary>6.3 and 6.8: the acceptance copy, a notification, and Today's "Proposal accepted" row.</summary>
    public async Task AcceptedAsync(Guid businessId, CateringProposalAccepted accepted, CancellationToken ct)
    {
        var issued = await documents.IssueAcceptanceAsync(accepted.Acceptance, ct);
        if (!issued.IsSuccess)
            logger.LogWarning("Proposal for quote {QuoteId} was accepted; its acceptance PDF was not stored: {Error}", accepted.LeadId, issued.Error);
        if (notifications is not null)
            await notifications.AddAsync(businessId, CateringNotificationTypes.ProposalAccepted, "Proposal accepted",
                $"{accepted.ClientName ?? accepted.Acceptance.SignerName} · version {accepted.Acceptance.VersionNumber} · by {accepted.Acceptance.SignerName}",
                accepted.Job.Id, null, ct, accepted.LeadId);
        await live.PublishAsync(businessId, "JobChanged", accepted.Job.Id, CateringLiveEvents.Today);
    }

    /// <summary>
    /// 6.9: the deposit due on acceptance was captured. The booking is confirmed without staff, its papers are drawn, and staff hear of
    /// it. Safe to call twice (the capture's answer and the Geek-POS event): only the first confirms.
    /// </summary>
    public async Task DepositPaidAsync(Guid businessId, Guid jobId, CancellationToken ct)
    {
        var settled = await jobs.SettleProposalDepositAsync(jobId, paid: true, ct);
        if (!settled.IsSuccess)
        {
            logger.LogWarning("The deposit for job {JobId} was paid, but the booking was not settled: {Error}", jobId, settled.Error);
            return;
        }
        if (settled.Value!.Confirmed)
        {
            var issued = await documents.IssueFulfillmentAsync(jobId, ct);
            if (!issued.IsSuccess) logger.LogWarning("Job {JobId} is confirmed by its deposit; its PDFs were not stored: {Error}", jobId, issued.Error);
            if (notifications is not null)
                await notifications.AddAsync(businessId, CateringNotificationTypes.ProposalDepositPaid, "Deposit paid · booking confirmed",
                    $"{settled.Value.ClientName ?? "Client"} · {settled.Value.Job.GuestCount} guests", jobId, null, ct, settled.Value.LeadId);
            if (mailer is not null) await mailer.OrderConfirmedAsync(businessId, settled.Value.Job, ct);
        }
        await live.PublishAsync(businessId, "JobChanged", jobId, CateringLiveEvents.Today, CateringLiveEvents.Kitchen);
    }

    /// <summary>6.9: the card was declined. The version stays accepted, not confirmed, and Today shows "Deposit not paid".</summary>
    public async Task DepositFailedAsync(Guid businessId, Guid jobId, CancellationToken ct)
    {
        var settled = await jobs.SettleProposalDepositAsync(jobId, paid: false, ct);
        if (!settled.IsSuccess) logger.LogWarning("Job {JobId}: the failed deposit was not recorded: {Error}", jobId, settled.Error);
        await live.PublishAsync(businessId, "JobChanged", jobId, CateringLiveEvents.Today);
    }

    private async Task<string?> ClientOfAsync(Guid leadId, CancellationToken ct)
    {
        var quote = await jobs.GetQuoteAsync(leadId, ct);
        return quote.Value is { } q ? q.AccountName ?? q.ContactName ?? q.Requester?.Name : null;
    }

    private static string Short(string text) => text.Length <= 80 ? text : text[..77] + "…";
}
