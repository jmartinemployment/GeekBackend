using GeekAPI.Controllers.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Interfaces.Voice;
using GeekApplication.Models.Catering;
using GeekApplication.Models.Voice;

namespace GeekAPI.Services.Catering;

/// <summary>
/// Track P4: where catering mail comes from. CATERING_EMAIL_DOMAIN is the platform sending domain every business sends from (until
/// White label gives a business its own); CATERING_EMAIL_WEBHOOK_SECRET verifies Resend's bounce and complaint webhooks;
/// GEEK_API_PUBLIC_URL makes the logo address in an email; CATERING_APP_URL is the one Geek-Cater site every link opens on.
/// </summary>
public sealed record CateringEmailSettings(string? FromDomain, string? WebhookSecret, Uri? PublicApiUrl, string GuestHostSuffix, Uri? AppUrl = null)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(FromDomain);

    public static CateringEmailSettings FromEnvironment() => From(Environment.GetEnvironmentVariable);

    public static CateringEmailSettings From(Func<string, string?> read)
    {
        static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        var api = Clean(read("GEEK_API_PUBLIC_URL"));
        var app = Clean(read("CATERING_APP_URL"));
        return new CateringEmailSettings(Clean(read("CATERING_EMAIL_DOMAIN")), Clean(read("CATERING_EMAIL_WEBHOOK_SECRET")),
            api is null ? null : new Uri(api.TrimEnd('/') + "/"), Clean(read("CATERING_GUEST_HOST_SUFFIX")) ?? CateringBusinessRules.PlatformHostSuffix,
            app is null ? null : new Uri(app.TrimEnd('/') + "/"));
    }

    /// <summary>The one Geek-Cater site: CATERING_APP_URL, else https://{platform suffix} (http for a local one).</summary>
    public Uri Site => AppUrl ?? new Uri($"{(GuestHostSuffix.Contains("localhost", StringComparison.OrdinalIgnoreCase) ? "http" : "https")}://{GuestHostSuffix}/");

    /// <summary>
    /// A link a guest opens from an email, on the one site: the path, and ?c={slug} naming the business, since the guest may not be signed in.
    /// </summary>
    public string GuestLink(string slug, string path) =>
        new Uri(Site, $"{path.TrimStart('/')}{(path.Contains('?', StringComparison.Ordinal) ? "&" : "?")}c={Uri.EscapeDataString(slug)}").ToString();

}

/// <summary>
/// Sends a business's transactional email (Track P4) through GeekAPI's Resend sender: From "{Business} &lt;noreply@{platform domain}&gt;",
/// Reply-To the business's own address, every word and color from its TenantBrand. An address that bounced or complained is never
/// mailed again; every message is logged with what became of it. Mail never stops the action that caused it: a failure is logged.
/// </summary>
public sealed class CateringMailer(
    IEmailSender sender,
    ICateringEmailStore store,
    ICateringBusinessStore businesses,
    ICateringLedgerStore ledger,
    ICateringJobStore jobs,
    ICateringMenuStore menu,
    CateringEmailSettings settings,
    ILogger<CateringMailer> logger)
{
    /// <summary>Sends one email; true when the provider took it.</summary>
    public async Task<bool> SendAsync(Guid businessId, Guid? fulfillmentId, string purpose, string? to, Func<TenantBrand, CateringEmailContent> render, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(to) || !to.Contains('@')) return false;
            var business = await businesses.GetAsync(businessId, ct);
            if (!business.IsSuccess) return false;
            var brand = BrandFor(business.Value!);
            var content = render(brand);
            if (!settings.IsConfigured)
            {
                logger.LogWarning("The {Purpose} email for business {BusinessId} was not sent: CATERING_EMAIL_DOMAIN is not set.", purpose, businessId);
                await store.RecordAsync(new RecordCateringEmailCommand(to, purpose, content.Subject, fulfillmentId, null, CateringEmailStatuses.Failed, "Email is not set up."), ct);
                return false;
            }
            if (await store.IsSuppressedAsync(to, ct) is { IsSuccess: true, Value: true })
            {
                await store.RecordAsync(new RecordCateringEmailCommand(to, purpose, content.Subject, fulfillmentId, null, CateringEmailStatuses.Suppressed,
                    "This address bounced or complained before."), ct);
                return false;
            }
            var sent = await sender.SendAsync(new EmailMessage(to.Trim(), content.Subject, content.Text, content.Html, $"catering:{purpose}")
            {
                From = $"{Header(brand.DisplayName)} <noreply@{settings.FromDomain}>",
                ReplyTo = brand.ReplyToEmail,
                Tags = [new("business", businessId.ToString("N")), new("purpose", purpose)],
            }, ct);
            await store.RecordAsync(new RecordCateringEmailCommand(to, purpose, content.Subject, fulfillmentId, sent.IsSuccess ? sent.Value : null,
                sent.IsSuccess ? CateringEmailStatuses.Sent : CateringEmailStatuses.Failed, sent.IsSuccess ? null : sent.Error), ct);
            return sent.IsSuccess;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The {Purpose} email for business {BusinessId} failed.", purpose, businessId);
            return false;
        }
    }

    /// <summary>The guest's confirmation: the job moved from draft to confirmed.</summary>
    public async Task OrderConfirmedAsync(Guid businessId, CateringJob job, CancellationToken ct)
    {
        if (await AlreadyAsync(job.Id, CateringEmailPurposes.OrderConfirmation, ct)) return;
        var (to, name) = await RecipientAsync(job.CustomerId, job.ContactId, job.ContactName ?? job.AccountName, ct);
        var order = await OrderAsync(businessId, job, name, ct);
        await SendAsync(businessId, job.Id, CateringEmailPurposes.OrderConfirmation, to, brand => CateringEmailTemplates.OrderConfirmation(brand, order), ct);
    }

    /// <summary>An order the business could not take: a draft cancelled with its reason.</summary>
    public async Task OrderDeclinedAsync(Guid businessId, CateringJob job, string? reason, CancellationToken ct)
    {
        var (to, name) = await RecipientAsync(job.CustomerId, job.ContactId, job.ContactName ?? job.AccountName, ct);
        var order = await OrderAsync(businessId, job, name, ct);
        await SendAsync(businessId, job.Id, CateringEmailPurposes.OrderDeclined, to, brand => CateringEmailTemplates.OrderDeclined(brand, order, reason), ct);
    }

    /// <summary>Sprint 6.10: emails the link for version N (or the options together) from the business; answers the address it went to.</summary>
    public async Task<string?> ProposalSentAsync(Guid businessId, Guid quoteId, CateringProposalLink link, CancellationToken ct)
    {
        var quote = await jobs.GetQuoteAsync(quoteId, ct);
        if (!quote.IsSuccess) return null;
        var q = quote.Value!;
        var business = await businesses.GetAsync(businessId, ct);
        if (!business.IsSuccess) return null;
        var (to, name) = await RecipientAsync(q.CustomerId, q.ContactId, q.ContactName ?? q.AccountName ?? q.Requester?.Name, ct);
        to ??= q.Requester?.Email;
        var url = settings.GuestLink(business.Value!.Slug, $"p/{Uri.EscapeDataString(link.Token)}");
        var zone = await ZoneAsync(q.LocationId, ct);
        var sent = await SendAsync(businessId, q.FulfillmentId, CateringEmailPurposes.ProposalSent, to,
            brand => CateringEmailTemplates.ProposalSent(brand, name, url, q.Current.DeliverByAt, zone, link.VersionNumbers ?? [link.VersionNumber], link.ExpiresAt), ct);
        return sent ? to : null;
    }

    /// <summary>A payment was taken (by card or PayPal through Geek-POS): what was paid, and what is still due.</summary>
    public async Task ReceiptAsync(Guid businessId, Guid jobId, int amountCents, string? method, CancellationToken ct)
    {
        var job = await jobs.GetJobAsync(jobId, ct);
        if (!job.IsSuccess || job.Value is null) return;
        var (to, name) = await RecipientAsync(job.Value.CustomerId, job.Value.ContactId, job.Value.ContactName ?? job.Value.AccountName, ct);
        var balance = job.Value.BookingId is Guid booking && await jobs.ScheduleAsync(booking, ct) is { IsSuccess: true } schedule
            ? schedule.Value!.BalanceCents
            : (await ledger.JobMoneyAsync(jobId, ct)).Value?.BalanceDueCents ?? 0;
        var zone = await ZoneAsync(job.Value.LocationId, ct);
        await SendAsync(businessId, jobId, CateringEmailPurposes.Receipt, to,
            brand => CateringEmailTemplates.Receipt(brand, name, amountCents, method, balance, DateTime.UtcNow, zone), ct);
    }

    /// <summary>The business's TenantBrand for email: its logo at a lasting public address, its own reply-to.</summary>
    public TenantBrand BrandFor(CateringBusiness business)
    {
        var logo = business.LogoKey is not null && settings.PublicApiUrl is not null
            ? new Uri(settings.PublicApiUrl, $"api/catering/public/logos/{business.Id:N}").ToString()
            : null;
        var brand = CateringPublicController.BrandOf(business, logo);
        return brand with { ReplyToEmail = brand.ReplyToEmail ?? business.ReplyToEmail };
    }

    private async Task<bool> AlreadyAsync(Guid jobId, string purpose, CancellationToken ct) =>
        await store.ForJobAsync(jobId, ct) is { IsSuccess: true } sent
        && sent.Value!.Any(m => m.Purpose == purpose && m.Status is CateringEmailStatuses.Sent or CateringEmailStatuses.Delivered);

    /// <summary>Who gets it: the job's contact when it has an email, else the client.</summary>
    private async Task<(string? Email, string Name)> RecipientAsync(string? customerId, string? contactId, string? fallbackName, CancellationToken ct)
    {
        if (customerId is null) return (null, fallbackName ?? "there");
        var customer = await ledger.GetCustomerAsync(customerId, ct);
        if (!customer.IsSuccess) return (null, fallbackName ?? "there");
        var contact = customer.Value!.Contacts.FirstOrDefault(c => c.Id == contactId && !string.IsNullOrWhiteSpace(c.Email));
        return contact is not null
            ? (contact.Email, contact.Name)
            : (customer.Value.Email, fallbackName ?? customer.Value.Name);
    }

    private async Task<CateringEmailOrder> OrderAsync(Guid businessId, CateringJob job, string name, CancellationToken ct)
    {
        var money = await ledger.JobMoneyAsync(job.Id, ct);
        var total = money.IsSuccess ? money.Value!.AppliedCents + money.Value.BalanceDueCents : 0;
        // Sprint 5.6: a storefront order's email carries the guest's own page for it (and "Order again" there).
        string? url = null;
        if (job.Storefront?.GuestToken is { } token && await businesses.GetAsync(businessId, ct) is { IsSuccess: true } business)
            url = settings.GuestLink(business.Value!.Slug, $"order/confirmed/{Uri.EscapeDataString(token)}");
        return new CateringEmailOrder(name, job.DeliverByAt, await ZoneAsync(job.LocationId, ct), job.GuestCount, job.ServiceStyle, job.Venue, total,
            url, job.Storefront is null ? null : CateringStorefront.Number(job.Id));
    }

    /// <summary>Sprint 5.7: a storefront order over the auto-accept limit is in; the business confirms it by phone.</summary>
    public async Task OrderReceivedAsync(Guid businessId, CateringJob job, string nextStep, CancellationToken ct)
    {
        if (await AlreadyAsync(job.Id, CateringEmailPurposes.OrderReceived, ct)) return;
        var (to, name) = await RecipientAsync(job.CustomerId, job.ContactId, job.ContactName ?? job.AccountName, ct);
        var order = await OrderAsync(businessId, job, name, ct);
        await SendAsync(businessId, job.Id, CateringEmailPurposes.OrderReceived, to, brand => CateringEmailTemplates.OrderReceived(brand, order, nextStep), ct);
    }

    /// <summary>Sprint 5.6: the code that lets a house account pay on invoice at checkout.</summary>
    public Task HouseCodeAsync(Guid businessId, string to, string code, int minutes, CancellationToken ct) =>
        SendAsync(businessId, null, CateringEmailPurposes.SignInCode, to, brand => CateringEmailTemplates.SignInCode(brand, code, minutes), ct);

    /// <summary>The portal: the invitation link, on the one site, opening the business's join page with the token.</summary>
    public async Task<bool> ClientInviteAsync(Guid businessId, string to, string name, string? account, string token, CancellationToken ct)
    {
        var business = await businesses.GetAsync(businessId, ct);
        if (!business.IsSuccess) return false;
        var url = new Uri(settings.Site, $"join/{Uri.EscapeDataString(business.Value!.Slug)}?invite={Uri.EscapeDataString(token)}").ToString();
        return await SendAsync(businessId, null, CateringEmailPurposes.ClientInvite, to,
            brand => CateringEmailTemplates.ClientInvite(brand, name, account, url, CateringClients.InviteDays), ct);
    }

    /// <summary>The portal: the person's request was approved; the link opens the business's join page, which signs them in.</summary>
    public async Task<bool> ClientApprovedAsync(Guid businessId, string to, string name, CancellationToken ct)
    {
        var business = await businesses.GetAsync(businessId, ct);
        if (!business.IsSuccess) return false;
        var url = new Uri(settings.Site, $"join/{Uri.EscapeDataString(business.Value!.Slug)}").ToString();
        return await SendAsync(businessId, null, CateringEmailPurposes.ClientApproved, to, brand => CateringEmailTemplates.ClientApproved(brand, name, url), ct);
    }

    private async Task<string> ZoneAsync(Guid locationId, CancellationToken ct) =>
        (await menu.ListLocationsAsync(ct)).Value?.FirstOrDefault(l => l.Id == locationId)?.TimeZone ?? "UTC";

    /// <summary>A display name safe in a From header: no quotes, angle brackets or line breaks.</summary>
    private static string Header(string name)
    {
        var kept = new string(name.Where(c => c is not ('"' or '<' or '>' or '\r' or '\n')).ToArray()).Trim();
        return kept.Length == 0 ? "Catering" : $"\"{kept}\"";
    }
}
