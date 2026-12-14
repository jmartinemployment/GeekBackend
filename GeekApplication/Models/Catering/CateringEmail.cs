using System.Globalization;
using System.Net;
using System.Text;

namespace GeekApplication.Models.Catering;

/// <summary>What a catering email is for (Track P4).</summary>
public static class CateringEmailPurposes
{
    public const string OrderConfirmation = "order_confirmation";
    public const string OrderDeclined = "order_declined";
    /// <summary>Sprint 5.7: a storefront order over the auto-accept limit was received; the business confirms it by phone.</summary>
    public const string OrderReceived = "order_received";
    public const string ProposalSent = "proposal_sent";
    public const string Receipt = "receipt";
    public const string SignInCode = "sign_in_code";
    /// <summary>The portal: an invitation to sign in as a client of an account.</summary>
    public const string ClientInvite = "client_invite";
    /// <summary>The portal: a request to sign in as a client was approved.</summary>
    public const string ClientApproved = "client_approved";
}

public static class CateringEmailStatuses
{
    public const string Sent = "sent";
    public const string Delivered = "delivered";
    public const string Bounced = "bounced";
    public const string Complained = "complained";
    public const string Failed = "failed";
    public const string Suppressed = "suppressed";
}

/// <summary>A message as the business sent it: to whom, why, about which job, and what became of it.</summary>
public sealed record CateringEmailRecord(
    Guid Id, string? ProviderId, string Recipient, string Purpose, string Subject, Guid? FulfillmentId, string Status, string? Detail, DateTime CreatedAt);

/// <summary>A rendered email: subject, HTML and its plain-text twin.</summary>
public sealed record CateringEmailContent(string Subject, string Html, string Text);

/// <summary>The order an email is about, in the guest's own words: when, how many, where, what it comes to.</summary>
/// <summary>OrderUrl (Sprint 5.6) is the guest's own page for a storefront order: the confirmation, and "Order again" from it.</summary>
public sealed record CateringEmailOrder(string ClientName, DateTime DeliverBy, string TimeZone, int GuestCount, string ServiceStyle, string? Venue, int TotalCents,
    string? OrderUrl = null, string? Number = null);

/// <summary>
/// The catering emails (Track P4). Every one reads the business's TenantBrand (name, logo, accent, footer, reply-to) and never names
/// the platform: a guest sees only the business. Each is HTML with a plain-text twin. The platform palette is used only where the
/// business set no accent of its own.
/// </summary>
public static class CateringEmailTemplates
{
    /// <summary>The platform palette's accent, used when a business has none (White label replaces it per business).</summary>
    public const string DefaultAccent = "#0B162A";

    public static CateringEmailContent OrderConfirmation(TenantBrand brand, CateringEmailOrder order) =>
        Render(brand, $"Your order with {brand.DisplayName} is confirmed",
            $"{order.ClientName}, your order is confirmed.",
            [
                $"{brand.DisplayName} confirmed your order for {When(order)}.",
                $"{order.GuestCount} guests · {Words(order.ServiceStyle)}{(string.IsNullOrWhiteSpace(order.Venue) ? "" : $" · {order.Venue}")}",
                $"Total {Money(order.TotalCents)}.",
                order.Number is null ? null : $"Order number {order.Number}. Keep this email to see your order or order it again.",
            ],
            order.OrderUrl is null ? null : "View your order", order.OrderUrl);

    /// <summary>Sprint 5.7: the order is in and waits for the business; nextStep is its own promise ("We'll confirm by phone within 2 hours.").</summary>
    public static CateringEmailContent OrderReceived(TenantBrand brand, CateringEmailOrder order, string nextStep) =>
        Render(brand, $"{brand.DisplayName} received your order",
            $"{order.ClientName}, your order is in.",
            [
                $"{brand.DisplayName} received your order for {When(order)}.",
                $"{order.GuestCount} guests · {Words(order.ServiceStyle)}{(string.IsNullOrWhiteSpace(order.Venue) ? "" : $" · {order.Venue}")}",
                $"Total {Money(order.TotalCents)}.",
                nextStep,
            ],
            order.OrderUrl is null ? null : "View your order", order.OrderUrl);

    public static CateringEmailContent OrderDeclined(TenantBrand brand, CateringEmailOrder order, string? reason) =>
        Render(brand, $"{brand.DisplayName} can't take your order",
            $"{order.ClientName}, we're sorry.",
            [
                $"{brand.DisplayName} can't take your order for {When(order)}.",
                string.IsNullOrWhiteSpace(reason) ? "Reply to this email and we'll help you find another date." : $"{reason.Trim()} Reply to this email and we'll help.",
            ],
            null, null);

    public static CateringEmailContent ProposalSent(TenantBrand brand, string clientName, string proposalUrl, DateTime? eventAt, string? timeZone,
        IReadOnlyList<int>? versions = null, DateTime? expiresAt = null) =>
        Render(brand, versions is { Count: > 1 } ? $"Your proposal options from {brand.DisplayName}" : $"Your proposal from {brand.DisplayName}",
            $"{clientName}, your proposal is ready.",
            [
                eventAt is { } at && timeZone is not null
                    ? $"{brand.DisplayName} prepared {Offered(versions)} for {Local(at, timeZone)}. Review it, ask for changes, or accept it online."
                    : $"{brand.DisplayName} prepared {Offered(versions)} for you. Review it, ask for changes, or accept it online.",
                expiresAt is { } ends && timeZone is not null ? $"This offer is open until {Local(ends.AddMinutes(-1), timeZone)}." : null,
            ],
            versions is { Count: > 1 } ? "Review the options" : "Review the proposal", proposalUrl);

    private static string Offered(IReadOnlyList<int>? versions) => versions switch
    {
        { Count: > 1 } => $"{versions.Count} options",
        { Count: 1 } => $"version {versions[0]} of a proposal",
        _ => "a proposal",
    };

    public static CateringEmailContent Receipt(TenantBrand brand, string clientName, int amountCents, string? method, int balanceCents, DateTime paidAt, string timeZone) =>
        Render(brand, $"Payment received by {brand.DisplayName}",
            $"Thank you, {clientName}.",
            [
                $"{brand.DisplayName} received {Money(amountCents)}{(string.IsNullOrWhiteSpace(method) ? "" : $" by {method}")} on {Local(paidAt, timeZone)}.",
                balanceCents > 0 ? $"Balance still due: {Money(balanceCents)}." : "Your order is paid in full.",
            ],
            null, null);

    public static CateringEmailContent SignInCode(TenantBrand brand, string code, int minutes) =>
        Render(brand, $"Your {brand.DisplayName} sign-in code: {code}",
            "Your sign-in code",
            [$"Enter {code} to sign in. It works once, for {minutes} minutes. If you didn't ask for it, ignore this email."],
            null, null);

    /// <summary>The portal: a client invitation, with the link that signs the person in to the caterer's site as their account.</summary>
    public static CateringEmailContent ClientInvite(TenantBrand brand, string name, string? account, string url, int days) =>
        Render(brand, $"{brand.DisplayName} invited you to order online",
            $"Hello {name}",
            [
                account is null
                    ? $"{brand.DisplayName} set up an online account for you. Order, see your orders and quotes, and reorder in a few clicks."
                    : $"{brand.DisplayName} set up an online account for you at {account}. Order, see your orders and quotes, and reorder in a few clicks.",
                $"Sign in, or create your sign-in with this email address. The link works once, for {days} days.",
            ],
            "Accept the invitation", url);

    /// <summary>The portal: the caterer approved the person's request; the link signs them in.</summary>
    public static CateringEmailContent ClientApproved(TenantBrand brand, string name, string url) =>
        Render(brand, $"You can now order online from {brand.DisplayName}",
            $"Hello {name}",
            [$"{brand.DisplayName} approved your account. Sign in to order, see your orders and quotes, and reorder."],
            "Sign in", url);

    private static CateringEmailContent Render(TenantBrand brand, string subject, string heading, IReadOnlyList<string?> paragraphs, string? buttonText, string? buttonUrl)
    {
        var accent = IsColor(brand.Accent) ? brand.Accent! : DefaultAccent;
        Func<string?, string> e = s => WebUtility.HtmlEncode(s ?? "");
        var html = new StringBuilder();
        html.Append("<!doctype html><html><body style=\"margin:0;padding:24px;background:#f6f6f6;font-family:Arial,Helvetica,sans-serif;color:#1a1a1a\">");
        html.Append("<table role=\"presentation\" width=\"100%\" style=\"max-width:560px;margin:0 auto;background:#ffffff;border-radius:8px\"><tr><td style=\"padding:28px\">");
        if (brand.LogoUrl is { } logo && Uri.TryCreate(logo, UriKind.Absolute, out var logoUri) && logoUri.Scheme == Uri.UriSchemeHttps)
            html.Append($"<img src=\"{e(logo)}\" alt=\"{e(brand.DisplayName)}\" style=\"max-height:56px;max-width:220px;margin-bottom:16px\">");
        else
            html.Append($"<p style=\"margin:0 0 16px;font-size:20px;font-weight:bold;color:{accent}\">{e(brand.DisplayName)}</p>");
        html.Append($"<h1 style=\"margin:0 0 12px;font-size:20px;color:{accent}\">{e(heading)}</h1>");
        foreach (var p in paragraphs.OfType<string>()) html.Append($"<p style=\"margin:0 0 12px;font-size:15px;line-height:1.5\">{e(p)}</p>");
        if (buttonText is not null && buttonUrl is not null)
            html.Append($"<p style=\"margin:20px 0\"><a href=\"{e(buttonUrl)}\" style=\"background:{accent};color:#ffffff;padding:12px 20px;border-radius:6px;text-decoration:none;font-weight:bold\">{e(buttonText)}</a></p>");
        html.Append($"<p style=\"margin:24px 0 0;font-size:12px;color:#666666\">{e(Footer(brand))}</p>");
        html.Append("</td></tr></table></body></html>");

        var text = new StringBuilder();
        text.AppendLine(brand.DisplayName).AppendLine().AppendLine(heading).AppendLine();
        foreach (var p in paragraphs.OfType<string>()) text.AppendLine(p).AppendLine();
        if (buttonText is not null && buttonUrl is not null) text.AppendLine($"{buttonText}: {buttonUrl}").AppendLine();
        text.AppendLine(Footer(brand));
        return new CateringEmailContent(subject, html.ToString(), text.ToString());
    }

    private static string Footer(TenantBrand brand) =>
        brand.FooterText is { Length: > 0 } footer ? footer
            : brand.ReplyToEmail is { Length: > 0 } reply ? $"{brand.DisplayName} · Reply to this email or write to {reply}." : brand.DisplayName;

    private static bool IsColor(string? value) =>
        value is { Length: 7 } v && v[0] == '#' && v[1..].All(Uri.IsHexDigit);

    private static string When(CateringEmailOrder order) => Local(order.DeliverBy, order.TimeZone);

    private static string Local(DateTime utc, string timeZone)
    {
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone); } catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { zone = TimeZoneInfo.Utc; }
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        return local.ToString("dddd, MMMM d 'at' h:mm tt", CultureInfo.GetCultureInfo("en-US"));
    }

    private static string Money(int cents) => (cents / 100m).ToString("C", CultureInfo.GetCultureInfo("en-US"));

    private static string Words(string value) => value.Replace('_', ' ');
}
