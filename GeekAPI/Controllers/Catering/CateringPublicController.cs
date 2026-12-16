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
/// Guest order, guest quote, and the proposal link (P1.3), on the one Geek-Cater site. The business comes from X-Catering-Host, which the
/// web sets from an emailed link's ?c={slug}, through the host table (an unknown host is 404 and nothing is guessed); otherwise from the
/// signed-in person's membership (a client, or staff looking at their own pages). A business with several locations lets the guest choose. A
/// proposal token opened for another business is not found, because every store call is scoped to the one business.
/// </summary>
[ApiController]
[Route("api/catering/public")]
[AllowAnonymous]
public sealed class CateringPublicController(
    ICateringBusinessStore businesses,
    ICateringMenuStore menu,
    ICateringJobStore jobs,
    CateringDocumentIssuer documents,
    CateringBusinessContext active,
    CateringCustomers customers,
    ICateringBooksEventStore books,
    CateringFileStorage? storage = null,
    CateringStorefrontCheckout? storefront = null,
    IGeekPos? pos = null,
    CateringMailer? mailer = null,
    CateringProposalEvents? proposals = null,
    ICateringPortalStore? portal = null) : ControllerBase
{
    public const string HostHeader = "X-Catering-Host";
    public const string PortalAliasHeader = CateringAuthConstants.PortalAliasHeader;

    private const string GuestTryAgain = "We couldn't take your order right now. Call us or try again shortly.";

    /// <summary>The business at this host: its TenantBrand and its locations.</summary>
    [HttpGet("business")]
    public async Task<IActionResult> Business(CancellationToken ct)
    {
        var guest = await GuestAsync(ct);
        if (guest.Error is not null) return guest.Error;
        var open = await customers.RequireConnectedAsync(ct);
        var cards = pos is { IsConfigured: true } && (await businesses.GetAsync(guest.Business!.BusinessId, ct)).Value?.Payments is { Ready: true };
        return Ok(guest.Business! with { OrderingOpen = open.IsSuccess, CardPayments = cards });
    }

    /// <summary>White-label DNN portal settings and published pages filtered by the caller's visibility tier.</summary>
    [HttpGet("portal")]
    public async Task<IActionResult> Portal(CancellationToken ct)
    {
        var guest = await GuestAsync(ct);
        if (guest.Error is not null) return guest.Error;
        var b = guest.Business!;
        var memberships = User.Identity?.IsAuthenticated == true ? CateringMemberships.From(User) : new Dictionary<Guid, IReadOnlySet<string>>();
        var isStaff = User.Identity?.IsAuthenticated == true &&
            (CateringMemberships.IsSuperUser(User) ||
             CateringMemberships.Allows(memberships, b.BusinessId, [CateringAuthConstants.AdminScope, CateringAuthConstants.SalesScope, CateringAuthConstants.KitchenScope, CateringAuthConstants.DriverScope]));
        var isClient = User.Identity?.IsAuthenticated == true &&
            (isStaff || CateringMemberships.Allows(memberships, b.BusinessId, [CateringAuthConstants.ClientScope, CateringAuthConstants.DemoScope]));

        CateringPortalSettings settings;
        IReadOnlyList<CateringPortalPage> pages;
        if (portal is not null)
        {
            var s = await portal.GetSettingsAsync(ct);
            settings = s.IsSuccess ? s.Value! : CateringPortalSettings.Default(b.Brand.DisplayName, DateTime.UtcNow);
            var p = await portal.ListPagesAsync(ct);
            pages = p.IsSuccess
                ? p.Value!.Where(page => page.Published && CateringPortalVisibility.VisibleTo(page.Visibility, isClient, isStaff)).ToList()
                : [];
        }
        else
        {
            settings = CateringPortalSettings.Default(b.Brand.DisplayName, DateTime.UtcNow);
            pages = [];
        }

        return Ok(new CateringPublicPortalPayload(b.BusinessId, b.Brand.DisplayName, settings, pages));
    }

    [HttpGet("zones")]
    public async Task<IActionResult> Zones([FromQuery] Guid? locationId, CancellationToken ct)
    {
        var location = await LocationAsync(locationId, ct);
        return location.Error ?? ToAction(await menu.ListZonesAsync(location.Id, ct));
    }

    /// <summary>
    /// The menu a guest can order from (Sprint 2.3, 5.8): through a special menu's link (?menu=slug), only that menu's items; otherwise the
    /// storefront's items and those of special menus still to come, which the storefront shows on their own dates.
    /// </summary>
    [HttpGet("menu")]
    public async Task<IActionResult> Menu([FromQuery] Guid? locationId, [FromQuery(Name = "menu")] string? slug, CancellationToken ct)
    {
        var location = await LocationAsync(locationId, ct);
        if (location.Error is not null) return location.Error;
        var items = await menu.ListItemsAsync(location.Id, ct);
        if (!items.IsSuccess) return ToAction(items);
        var specials = await CurrentSpecialsAsync(location.Id, ct);
        HashSet<Guid> shown;
        if (!string.IsNullOrWhiteSpace(slug))
        {
            var named = specials.FirstOrDefault(m => string.Equals(m.Slug, slug.Trim(), StringComparison.OrdinalIgnoreCase));
            if (named is null) return NotFound("That menu is not offered.");
            shown = named.ItemIds.ToHashSet();
        }
        else
        {
            shown = items.Value!.Where(i => i.OnStorefront).Select(i => i.Id).ToHashSet();
            foreach (var m in specials.Where(m => m.Mode is CateringSpecialMenuModes.Add or CateringSpecialMenuModes.Replace)) shown.UnionWith(m.ItemIds);
        }
        // Sprint 4.5: a guest never sees what an item costs the business.
        return Ok(items.Value!.Where(i => i.Active && shown.Contains(i.Id)).Select(i => i with { UnitCostCents = null }).Select(i =>
            i.PhotoKey is { } key && storage is { IsConfigured: true } ? i with { PhotoUrl = storage.View(active.BusinessId!.Value, key)?.Url } : i).ToList());
    }

    /// <summary>A guest's view of a special menu (Sprint 5.8): its name, link, dates, mode and items. Never its row version.</summary>
    public sealed record GuestSpecialMenu(string Name, string Slug, DateOnly StartsOn, DateOnly EndsOn, string Mode, IReadOnlyList<Guid> ItemIds, string Dates);

    /// <summary>The location's special menus that have not ended (Sprint 5.8), for the storefront to show on their dates.</summary>
    [HttpGet("special-menus")]
    public async Task<IActionResult> SpecialMenus([FromQuery] Guid? locationId, CancellationToken ct)
    {
        var location = await LocationAsync(locationId, ct);
        if (location.Error is not null) return location.Error;
        return Ok((await CurrentSpecialsAsync(location.Id, ct))
            .Select(m => new GuestSpecialMenu(m.Name, m.Slug, m.StartsOn, m.EndsOn, m.Mode, m.ItemIds, CateringSpecialMenus.Dates(m))).ToList());
    }

    /// <summary>
    /// The storefront's slots on a local day (Sprint 5.2): each open, or closed with its reason ("Full", "Needs 24 hours' notice",
    /// "Closed: holiday", "Outside delivery hours"). orderCents, when the cart is known, closes a slot this order would overfill.
    /// </summary>
    [HttpGet("slots")]
    public async Task<IActionResult> Slots([FromQuery] Guid? locationId, [FromQuery] DateOnly date, [FromQuery] bool delivery = true,
        [FromQuery] int orderCents = 0, [FromQuery(Name = "menu")] string? slug = null, CancellationToken ct = default)
    {
        var location = await LocationAsync(locationId, ct);
        if (location.Error is not null) return location.Error;
        if (date == default) return BadRequest("Pick a date.");
        var slots = await jobs.SlotsAsync(new CateringSlotQuery(location.Id, date, delivery, orderCents, string.IsNullOrWhiteSpace(slug) ? null : slug.Trim()), ct);
        // A location with no time zone has no slots yet: the guest is told ordering is not open, never a setting's name.
        return slots.ErrorCode == CateringFailureCodes.InvalidRequest
            ? StatusCode(StatusCodes.Status412PreconditionFailed, CateringGuestOrders.NotOpen)
            : ToAction(slots);
    }

    /// <summary>What checkout answers the guest: the outcome, the order's link and number, the money, and (by card) the payment to finish.</summary>
    public sealed record CheckoutAnswer(string Outcome, Guid? OrderId, string? Token, string? Number, int TotalCents, int DueNowCents,
        DateTime? HoldExpiresAt, CateringSlot? NextOpen, string NextStep, GeekPosCheckout? Payment = null, bool Refunded = false);

    public sealed record CaptureBody(Guid SessionId, string? Token);

    public sealed record HouseEmailBody(string? Email);

    public sealed record HouseCodeBody(string? Email, string? Code);

    /// <summary>
    /// Checkout (Sprint 5.6). The order is checked as a guest order (a service the business takes online, an open day and slot, every
    /// choice made) and placed at once. By card, its slot is held while the guest pays through Geek-POS with the business's provider;
    /// the answer carries the payment to finish. On invoice (a house account recognized by an emailed code), it is confirmed now, or
    /// waits for staff over the auto-accept limit. When the slot filled first, nothing is placed: 409 with the next open time.
    /// </summary>
    [HttpPost("checkout")]
    public async Task<IActionResult> Checkout([FromBody] CateringGuestCheckoutCommand? checkout, CancellationToken ct)
    {
        if (checkout?.Order is not { } order) return BadRequest("An order is required.");
        if (!CateringPaymentChoices.IsKnown(checkout.Payment)) return BadRequest("Choose how to pay.");
        var location = await LocationAsync(order.LocationId == Guid.Empty ? null : order.LocationId, ct);
        if (location.Error is not null) return location.Error;
        var businessId = active.BusinessId!.Value;
        // An order needs a customer in the business's Geek-Accounting workspace (P2.3); until it is connected, ordering is closed.
        var connected = await customers.RequireConnectedAsync(ct);
        if (!connected.IsSuccess)
            return connected.ErrorCode == CateringFailureCodes.NotConnected
                ? StatusCode(StatusCodes.Status412PreconditionFailed, CateringGuestOrders.NotOpen)
                : StatusCode(StatusCodes.Status503ServiceUnavailable, GuestTryAgain);
        // 1.4: the server finds the zone from the ZIP and sets the clocks from the location's rules; the guest sends neither.
        var locations = await menu.ListLocationsAsync(ct);
        if (!locations.IsSuccess) return ToAction(locations);
        var place = locations.Value!.First(l => l.Id == location.Id);
        var zones = await menu.ListZonesAsync(place.Id, ct);
        if (!zones.IsSuccess) return ToAction(zones);
        var (command, refusal) = CateringGuestOrders.ToEvent(order, place, zones.Value!);
        if (refusal is not null) return BadRequest(refusal);
        // Sprint 2.3: a guest orders only what the storefront shows.
        var offered = await menu.ListItemsAsync(place.Id, ct);
        if (!offered.IsSuccess) return ToAction(offered);
        // Sprint 5.8: on that day, the special menu the link names, or the default storefront with its add and replace menus.
        var day = CateringTime.LocalDate(command!.DeliverByAt, CateringTime.Zone(place.TimeZone ?? "UTC"));
        var offeredIds = CateringSpecialMenus.Offered(offered.Value!, await CurrentSpecialsAsync(place.Id, ct), day, order.Menu);
        var open = offered.Value!.Where(i => offeredIds.Contains(i.Id)).ToDictionary(i => i.Id);
        if (order.Lines.Any(l => !open.ContainsKey(l.CateringItemId)))
            return BadRequest("Something in the cart is not on the menu for that day. Remove it, or pick another day.");
        // Sprint 5.1 and 5.2: a style the business takes online, on a day it is open, in an open slot.
        var slotRefusal = await SlotRefusalAsync(place, command!, CateringGuestOrders.FoodCents(order, open), ct, order.Menu);
        if (slotRefusal is not null) return slotRefusal;

        string customerId;
        string? contactId;
        CateringPaymentsLink? link = null;
        var byCard = checkout.Payment == CateringPaymentChoices.Card;
        // The portal: a signed-in client orders as their own account; no details to type and no code to ask for.
        var client = await SignedInClientAsync(ct);
        if (client is not null && !byCard && !client.PayLater)
            return BadRequest("Paying by invoice is for house accounts. Pay by card, or ask us about an account.");
        if (byCard)
        {
            if (pos is not { IsConfigured: true } || (await businesses.GetAsync(businessId, ct)).Value?.Payments is not { Ready: true } ready)
                return StatusCode(StatusCodes.Status412PreconditionFailed, "Card payment isn't available right now. Call us to order, or request a quote.");
            link = ready;
        }
        if (client is not null)
        {
            (customerId, contactId) = (client.CustomerId!, client.ContactId);
        }
        else if (byCard)
        {
            var customer = await customers.ResolveAsync(new CateringCustomerChoice(null, null, Blank(checkout.Company), order.ContactName, order.ContactEmail, order.ContactPhone), ct);
            if (!customer.IsSuccess)
            {
                // A guest never sees Geek-Accounting's own words.
                return customer.ErrorCode switch
                {
                    CateringFailureCodes.NotConnected => StatusCode(StatusCodes.Status412PreconditionFailed, CateringGuestOrders.NotOpen),
                    CateringFailureCodes.InvalidRequest => BadRequest("Check your name, email and phone, then try again."),
                    _ => StatusCode(StatusCodes.Status503ServiceUnavailable, GuestTryAgain),
                };
            }
            (customerId, contactId) = customer.Value;
        }
        else
        {
            if (storefront?.HouseAccountOf(businessId, checkout.HouseToken) is not { } house)
                return BadRequest("Paying by invoice is for house accounts. Enter the code we emailed you, or pay by card.");
            (customerId, contactId) = house;
        }

        var notes = new CateringEventNotes(null, Blank(checkout.DriverNote), null, []);
        var placed = await jobs.PlaceStorefrontOrderAsync(new CateringStorefrontPlaceCommand(
            command! with { CustomerId = customerId, ContactId = contactId, EventNotes = notes },
            checkout.PoNumber, checkout.CostCenter, checkout.TaxExemptRequested, byCard ? CateringStorefront.HoldMinutes : null,
            string.IsNullOrWhiteSpace(order.Menu) ? null : order.Menu.Trim()), ct);
        if (!placed.IsSuccess) return ToAction(placed);
        var result = placed.Value!;
        var reply = place.QuoteReplyTime;
        if (result.Outcome == CateringStorefrontOutcomes.Full || result.Job is null)
            return Conflict(Answer(result, reply));
        if (byCard)
        {
            var payment = await pos!.CreateCheckoutAsync(link!.MerchantId, result.DueNowCents, CateringPosEventTypes.ReferenceFor(result.Job.Id),
                $"Order {CateringStorefront.Number(result.Job.Id)}", customerId, null, $"storefront-{result.Job.Id:N}", ct);
            // The hold ends by itself when no payment follows, freeing the slot.
            if (!payment.IsSuccess) return StatusCode(StatusCodes.Status502BadGateway, "We couldn't start the payment. Try again in a moment.");
            return Ok(Answer(result, reply) with { Payment = payment.Value });
        }
        if (storefront is not null) await storefront.AnnounceAsync(businessId, result, ct);
        return Created($"/api/catering/public/orders/{result.GuestToken}", Answer(result, reply));
    }

    /// <summary>
    /// The guest's card was approved in the provider's fields: capture it, and confirm the order (or set it waiting). A hold that ran out
    /// while the guest paid is taken back when its slot still has room; otherwise the payment is refunded at once and the answer is 409
    /// with the next open time. The order's link is the guest's proof that the order is theirs.
    /// </summary>
    [HttpPost("checkout/{id:guid}/capture")]
    public async Task<IActionResult> CapturePayment(Guid id, [FromBody] CaptureBody? body, CancellationToken ct)
    {
        if (body is null || body.SessionId == Guid.Empty) return BadRequest("The payment is missing.");
        var guest = await GuestAsync(ct, body.Token, "order");
        if (guest.Error is not null) return guest.Error;
        var businessId = active.BusinessId!.Value;
        var job = await jobs.GetJobAsync(id, ct);
        if (!job.IsSuccess || job.Value?.Storefront?.GuestToken is not { } token || !SameToken(token, body.Token))
            return NotFound("That order does not exist.");
        if (pos is not { IsConfigured: true } || (await businesses.GetAsync(businessId, ct)).Value?.Payments is not { Ready: true } link)
            return StatusCode(StatusCodes.Status412PreconditionFailed, "Card payment isn't available right now. Call us to order.");
        var captured = await pos.CaptureAsync(link.MerchantId, body.SessionId, $"capture-{body.SessionId:N}", ct);
        if (!captured.IsSuccess) return StatusCode(StatusCodes.Status402PaymentRequired, "The card was not charged. Check it, or try another card.");
        var reply = await ReplyAsync(job.Value.LocationId, ct);
        if (captured.Value!.Status == "pending")
            return Accepted(new CheckoutAnswer(CateringStorefrontOutcomes.Held, id, token, CateringStorefront.Number(id), 0, 0, null, null,
                "Your payment is processing. We'll email you as soon as it clears."));
        var p = captured.Value;
        await books.ApplyPosEventAsync(new CateringPosEvent($"local-{CateringPosEventTypes.PaymentCaptured}-{p.PaymentId:N}-{p.RefundedMinor}",
            CateringPosEventTypes.PaymentCaptured, JsonSerializer.SerializeToElement(new
            {
                paymentId = p.PaymentId, reference = p.Reference, amountMinor = p.AmountMinor, refundedMinor = p.RefundedMinor, feeMinor = p.FeeMinor,
                methodSummary = p.MethodSummary,
            })), ct);
        if (storefront is null) return StatusCode(StatusCodes.Status503ServiceUnavailable, GuestTryAgain);
        var settled = await storefront.SettlePaidAsync(businessId, id, p, ct);
        if (!settled.IsSuccess) return ToAction(settled);
        var answer = Answer(settled.Value!, reply);
        return settled.Value!.Outcome == CateringStorefrontOutcomes.Full
            ? Conflict(answer with { Refunded = true, NextStep = "That time filled up before your payment finished. We refunded it in full. Pick another time." })
            : Ok(answer);
    }

    /// <summary>The guest's own page for an order (Sprint 5.6): confirmation, the email's link, and "Order again".</summary>
    [HttpGet("orders/{token}")]
    public async Task<IActionResult> GuestOrder(string token, CancellationToken ct)
    {
        var guest = await GuestAsync(ct, token, "order");
        if (guest.Error is not null) return guest.Error;
        return ToAction(await jobs.GuestOrderAsync(token, ct));
    }

    /// <summary>
    /// A house account asks for its code (Sprint 5.6). The answer is the same whether or not the email is on one, so nobody learns which
    /// addresses are house accounts.
    /// </summary>
    [HttpPost("house-account/code")]
    public async Task<IActionResult> HouseAccountCode([FromBody] HouseEmailBody? body, CancellationToken ct)
    {
        var guest = await GuestAsync(ct);
        if (guest.Error is not null) return guest.Error;
        if (CateringStorefront.Email(body?.Email) is null) return BadRequest("Enter the email on your account.");
        var issued = await jobs.IssueHouseCodeAsync(new CateringHouseCodeRequest(body!.Email!), ct);
        if (issued.IsSuccess && mailer is not null)
            await mailer.HouseCodeAsync(active.BusinessId!.Value, issued.Value!.Account.Email, issued.Value.Code, issued.Value.Minutes, ct);
        return Accepted(new { message = "If that email is on a house account, we sent it a code. It works for 10 minutes." });
    }

    /// <summary>Checks the code; the answer is a two-hour token that lets this guest pay on invoice, and the account's name.</summary>
    [HttpPost("house-account/verify")]
    public async Task<IActionResult> HouseAccountVerify([FromBody] HouseCodeBody? body, CancellationToken ct)
    {
        var guest = await GuestAsync(ct);
        if (guest.Error is not null) return guest.Error;
        var checkedCode = await jobs.VerifyHouseCodeAsync(new CateringHouseCodeCheck(body?.Email ?? "", body?.Code ?? ""), ct);
        if (!checkedCode.IsSuccess) return BadRequest("That code is not right, or it has expired. Ask for a new one.");
        var token = storefront?.HouseToken(active.BusinessId!.Value, checkedCode.Value!);
        return token is null
            ? StatusCode(StatusCodes.Status503ServiceUnavailable, GuestTryAgain)
            : Ok(new { token, name = checkedCode.Value!.Name });
    }

    /// <summary>The location's special menus that have not ended yet (its own today).</summary>
    private async Task<IReadOnlyList<CateringSpecialMenu>> CurrentSpecialsAsync(Guid locationId, CancellationToken ct)
    {
        var all = await menu.ListSpecialMenusAsync(locationId, ct);
        if (!all.IsSuccess) return [];
        var zone = (await menu.ListLocationsAsync(ct)).Value?.FirstOrDefault(l => l.Id == locationId)?.TimeZone;
        var today = CateringTime.IsValidZone(zone) ? CateringTime.LocalDate(DateTime.UtcNow, CateringTime.Zone(zone!)) : DateOnly.FromDateTime(DateTime.UtcNow);
        return all.Value!.Where(m => m.EndsOn >= today).ToList();
    }

    private static CheckoutAnswer Answer(CateringStorefrontOrder order, string? reply) =>
        new(order.Outcome, order.Job?.Id, order.GuestToken, order.Job is null ? null : CateringStorefront.Number(order.Job.Id), order.TotalCents,
            order.DueNowCents, order.HoldExpiresAt, order.NextOpen, CateringStorefront.NextStep(order.Outcome, reply));

    private async Task<string?> ReplyAsync(Guid locationId, CancellationToken ct) =>
        (await menu.ListLocationsAsync(ct)).Value?.FirstOrDefault(l => l.Id == locationId)?.QuoteReplyTime;

    private static bool SameToken(string expected, string? given) =>
        given is not null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(given));

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("quotes")]
    public async Task<IActionResult> Quote([FromBody] CateringQuoteRequestCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A quote request is required.");
        var location = await LocationAsync(command.LocationId == Guid.Empty ? null : command.LocationId, ct);
        if (location.Error is not null) return location.Error;
        // 1.5: a lead and an empty draft on /quotes. The proposal PDF is drawn once staff complete the draft.
        var result = await jobs.RequestQuoteAsync(command with { LocationId = location.Id, Source = null }, ct);
        if (!result.IsSuccess) return ToAction(result);
        return Created($"/api/catering/public/quotes/{result.Value!.Id}", new { result.Value.Id });
    }

    /// <summary>The proposal page (Sprint 6.5). The first open of a link is recorded: "Viewed" on the quote, and a notification (6.1).</summary>
    [HttpGet("proposals/{token}")]
    public async Task<IActionResult> Open(string token, CancellationToken ct)
    {
        var guest = await GuestAsync(ct, token, "proposal");
        if (guest.Error is not null) return guest.Error;
        var result = await jobs.OpenProposalAsync(token, ct);
        if (!result.IsSuccess) return ToAction(result);
        Response.Headers.ETag = $"\"{result.Value!.BookingVersion}\"";
        if (result.Value.FirstView && proposals is not null) await proposals.ViewedAsync(active.BusinessId!.Value, result.Value, ct);
        return Ok(result.Value);
    }

    /// <summary>The client's Accept (6.2, 6.3): the option, the typed name and the tick, the picks, and a gratuity.</summary>
    public sealed record AcceptBody(Guid VersionId, string? Name, bool Agreed, int StatedVersionNumber, CateringProposalPicks? Picks, int? GratuityPpm,
        string? IpAddress, string? UserAgent);

    /// <summary>
    /// Accept (6.3): If-Match is the booking version the page was read at. A changed page is 409 with the current one ("This proposal
    /// changed while you were reading it"); an expired, superseded or revoked link is 400 with a plain sentence. The answer is the page,
    /// now accepted, with the deposit due on acceptance (6.9).
    /// </summary>
    [HttpPost("proposals/{token}/accept")]
    public async Task<IActionResult> Accept(string token, [FromBody] AcceptBody? body, CancellationToken ct)
    {
        if (!uint.TryParse(Request.Headers.IfMatch.ToString().Trim().Trim('"'), out var version))
            return BadRequest("If-Match is required and must be the booking version.");
        if (body is null || body.VersionId == Guid.Empty) return BadRequest("Choose the option to accept.");
        var guest = await GuestAsync(ct, token, "proposal");
        if (guest.Error is not null) return guest.Error;
        var ip = Blank(body.IpAddress) ?? HttpContext.Connection.RemoteIpAddress?.ToString();
        var userAgent = Blank(body.UserAgent) ?? Request.Headers.UserAgent.ToString();
        var write = await jobs.AcceptProposalAsync(new CateringProposalAcceptCommand(token, version, body.VersionId, body.Name, body.Agreed,
            body.StatedVersionNumber, body.Picks, body.GratuityPpm, ip, userAgent), ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Current is not null)
        {
            Response.Headers.ETag = $"\"{write.Current.BookingVersion}\"";
            return Conflict(write.Current);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringProposalPageView>.Failure(write.Error ?? "The proposal was not accepted.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        if (proposals is not null) await proposals.AcceptedAsync(active.BusinessId!.Value, write.Accepted!, ct);
        var page = await jobs.OpenProposalAsync(token, ct);
        return page.IsSuccess ? Ok(page.Value) : StatusCode(StatusCodes.Status201Created, new { accepted = write.Accepted!.Acceptance });
    }

    public sealed record PriceBody(Guid VersionId, CateringProposalPicks? Picks, int? GratuityPpm);

    /// <summary>The total as the client picks (6.2): the money and the deposit for these picks, by the rules Accept applies.</summary>
    [HttpPost("proposals/{token}/price")]
    public async Task<IActionResult> Price(string token, [FromBody] PriceBody? body, CancellationToken ct)
    {
        if (body is null || body.VersionId == Guid.Empty) return BadRequest("Choose an option.");
        var guest = await GuestAsync(ct, token, "proposal");
        if (guest.Error is not null) return guest.Error;
        return ToAction(await jobs.PriceProposalAsync(new CateringProposalPriceCommand(token, body.VersionId, body.Picks, body.GratuityPpm), ct));
    }

    public sealed record ChangeBody(Guid? VersionId, string? Name, string? Email, string? Message);

    /// <summary>Ask for a change (6.4): on the quote's Activity, in Notifications, and on an open Today without a reload.</summary>
    [HttpPost("proposals/{token}/changes")]
    public async Task<IActionResult> AskForChange(string token, [FromBody] ChangeBody? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("Tell us what you would like to change.");
        var guest = await GuestAsync(ct, token, "proposal");
        if (guest.Error is not null) return guest.Error;
        var result = await jobs.RequestProposalChangeAsync(new CateringChangeRequestCommand(token, body.VersionId, body.Name, body.Email, body.Message), ct);
        if (!result.IsSuccess) return ToAction(result);
        if (proposals is not null) await proposals.ChangeRequestedAsync(active.BusinessId!.Value, result.Value!, ct);
        return Accepted(new { message = "Thank you. We have your request and will send an updated proposal." });
    }

    public sealed record DepositAnswer(int AmountCents, GeekPosCheckout Payment);

    /// <summary>
    /// The deposit due on acceptance (6.9): starts the payment in Geek-POS's hosted fields for what is still due on it, referencing the job
    /// the acceptance made.
    /// </summary>
    [HttpPost("proposals/{token}/deposit")]
    public async Task<IActionResult> StartDeposit(string token, CancellationToken ct)
    {
        var guest = await GuestAsync(ct, token, "proposal");
        if (guest.Error is not null) return guest.Error;
        var businessId = active.BusinessId!.Value;
        var page = await jobs.OpenProposalAsync(token, ct);
        if (!page.IsSuccess) return ToAction(page);
        if (page.Value!.Acceptance is not { FulfillmentId: Guid jobId } accepted)
            return BadRequest("Accept the proposal first.");
        var due = accepted.DepositCents - accepted.DepositPaidCents;
        if (accepted.Confirmed || due <= 0) return BadRequest("Nothing is due now.");
        if (pos is not { IsConfigured: true } || (await businesses.GetAsync(businessId, ct)).Value?.Payments is not { Ready: true } link)
            return StatusCode(StatusCodes.Status412PreconditionFailed, "Card payment isn't available right now. We'll be in touch about the deposit.");
        var job = await jobs.GetJobAsync(jobId, ct);
        if (!job.IsSuccess || job.Value is null) return NotFound("That proposal does not exist.");
        var payment = await pos.CreateCheckoutAsync(link.MerchantId, due, CateringPosEventTypes.ReferenceFor(jobId),
            $"Deposit, proposal version {accepted.VersionNumber}", job.Value.CustomerId, null, $"deposit-{jobId:N}-{Guid.NewGuid():N}", ct);
        if (!payment.IsSuccess) return StatusCode(StatusCodes.Status502BadGateway, "We couldn't start the payment. Try again in a moment.");
        return Ok(new DepositAnswer(due, payment.Value!));
    }

    /// <summary>
    /// The client's card was approved in the provider's fields: capture it. Paid confirms the booking without staff (6.9); declined leaves
    /// the version accepted but unconfirmed, and Today shows it.
    /// </summary>
    [HttpPost("proposals/{token}/deposit/capture")]
    public async Task<IActionResult> CaptureDeposit(string token, [FromBody] CaptureBody? body, CancellationToken ct)
    {
        if (body is null || body.SessionId == Guid.Empty) return BadRequest("The payment is missing.");
        var guest = await GuestAsync(ct, token, "proposal");
        if (guest.Error is not null) return guest.Error;
        var businessId = active.BusinessId!.Value;
        var page = await jobs.OpenProposalAsync(token, ct);
        if (!page.IsSuccess) return ToAction(page);
        if (page.Value!.Acceptance is not { FulfillmentId: Guid jobId }) return BadRequest("Accept the proposal first.");
        if (pos is not { IsConfigured: true } || (await businesses.GetAsync(businessId, ct)).Value?.Payments is not { Ready: true } link)
            return StatusCode(StatusCodes.Status412PreconditionFailed, "Card payment isn't available right now. We'll be in touch about the deposit.");
        var captured = await pos.CaptureAsync(link.MerchantId, body.SessionId, $"capture-{body.SessionId:N}", ct);
        if (!captured.IsSuccess)
        {
            if (proposals is not null) await proposals.DepositFailedAsync(businessId, jobId, ct);
            return StatusCode(StatusCodes.Status402PaymentRequired, "The card was not charged. Check it, or try another card. Your acceptance is saved.");
        }
        if (captured.Value!.Status == "pending")
            return Accepted(new { message = "Your payment is processing. We'll email you as soon as it clears." });
        var p = captured.Value;
        await books.ApplyPosEventAsync(new CateringPosEvent($"local-{CateringPosEventTypes.PaymentCaptured}-{p.PaymentId:N}-{p.RefundedMinor}",
            CateringPosEventTypes.PaymentCaptured, JsonSerializer.SerializeToElement(new
            {
                paymentId = p.PaymentId, reference = p.Reference, amountMinor = p.AmountMinor, refundedMinor = p.RefundedMinor, feeMinor = p.FeeMinor,
                methodSummary = p.MethodSummary,
            })), ct);
        if (proposals is not null) await proposals.DepositPaidAsync(businessId, jobId, ct);
        var fresh = await jobs.OpenProposalAsync(token, ct);
        return fresh.IsSuccess ? Ok(fresh.Value) : Ok(page.Value);
    }

    /// <summary>The PDF of an option's version (6.5): its acceptance copy once accepted, otherwise the proposal.</summary>
    [HttpGet("proposals/{token}/pdf")]
    public async Task<IActionResult> ProposalPdf(string token, [FromQuery] Guid version, CancellationToken ct)
    {
        var guest = await GuestAsync(ct, token, "proposal");
        if (guest.Error is not null) return guest.Error;
        var page = await jobs.OpenProposalAsync(token, ct);
        if (!page.IsSuccess) return ToAction(page);
        if (page.Value!.Options.All(o => o.Proposal.ProposalVersionId != version)) return NotFound("That version is not on this proposal.");
        var file = await documents.ClientPdfAsync(version, ct);
        if (!file.IsSuccess || file.Value is null) return ToAction(file);
        var number = page.Value.Options.First(o => o.Proposal.ProposalVersionId == version).Proposal.VersionNumber;
        return File(file.Value.Pdf, "application/pdf", $"proposal-version-{number}.pdf");
    }

    /// <summary>
    /// Why a guest cannot have this style, day and time (5.1, 5.2), as a 400 the guest can act on; null when the slot is open. A style the
    /// business does not take online points to /quote.
    /// </summary>
    private async Task<IActionResult?> SlotRefusalAsync(CateringLocation place, CateringEventCommand command, int foodCents, CancellationToken ct,
        string? slug = null)
    {
        var settings = place.Ordering ?? CateringOrderingSettings.Default;
        if (!settings.OffersOnline(command.ServiceStyle))
            return BadRequest(CateringGuestOrders.StyleNotOnline(command.ServiceStyle));
        if (string.IsNullOrWhiteSpace(place.TimeZone))
            return StatusCode(StatusCodes.Status412PreconditionFailed, CateringGuestOrders.NotOpen);
        var day = CateringTime.LocalDate(command.DeliverByAt, CateringTime.Zone(place.TimeZone));
        var slots = await jobs.SlotsAsync(new CateringSlotQuery(place.Id, day, command.ServiceStyle != CateringServiceStyles.Pickup, foodCents,
            string.IsNullOrWhiteSpace(slug) ? null : slug.Trim()), ct);
        if (!slots.IsSuccess) return ToAction(slots);
        if (slots.Value!.Closed is { } closed) return BadRequest($"{closed}. Pick another day.");
        var slot = CateringSlots.At(slots.Value, command.DeliverByAt);
        if (slot is null) return BadRequest("Pick one of the times shown.");
        return slot.Open ? null : BadRequest($"That time is closed: {slot.Reason}. Pick another time.");
    }

    /// <summary>
    /// Resolves the active business for public/client portal endpoints:
    /// 1) Verified custom DNN Parent Portal Alias (X-Catering-Portal-Alias, strictly kind = 'custom' and verified_at != null).
    /// 2) Server-side opaque token lookup (token_business_index) for emailed /p/[token] or /order/confirmed/[token] links.
    /// 3) Signed-in GeekOAuth portal membership (or SuperUser with X-Catering-Business).
    /// Unverified aliases and platform wildcard subdomains are refused with 404.
    /// </summary>
    private async Task<(CateringGuestBusiness? Business, IActionResult? Error)> GuestAsync(
        CancellationToken ct,
        string? token = null,
        string? tokenKind = null)
    {
        Result<CateringBusiness> found;
        var alias = CateringBusinessRules.CanonicalHost(Request.Headers[PortalAliasHeader].ToString());
        var legacyHost = alias is null ? CateringBusinessRules.CanonicalHost(Request.Headers[HostHeader].ToString()) : null;
        if (alias is not null)
        {
            found = await businesses.FindByVerifiedAliasAsync(alias, ct);
        }
        else if (legacyHost is not null)
        {
            // Strictly verified custom Portal Aliases only; platform wildcard subdomains are retired.
            found = await businesses.FindByVerifiedAliasAsync(legacyHost, ct);
        }
        else if (!string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(tokenKind))
        {
            var tokenHash = CateringClients.Hash(token.Trim());
            var byToken = await businesses.FindBusinessByTokenHashAsync(tokenHash, tokenKind, ct);
            if (byToken.IsSuccess)
            {
                found = await businesses.GetAsync(byToken.Value, ct);
            }
            else if (MemberBusiness() is { } memberForToken)
            {
                found = await businesses.GetAsync(memberForToken, ct);
            }
            else
            {
                return (null, NotFound("No business is served here."));
            }
        }
        else if (MemberBusiness() is { } member)
        {
            found = await businesses.GetAsync(member, ct);
        }
        else
        {
            return (null, NotFound("No business is served here."));
        }
        if (!found.IsSuccess)
            return (null, found.ErrorCode is CateringFailureCodes.NotFound or CateringFailureCodes.InvalidRequest
                ? NotFound("No business is served here.")
                : ToAction(found));

        active.BusinessId = found.Value!.Id;
        var locations = await menu.ListLocationsAsync(ct);
        if (!locations.IsSuccess) return (null, ToAction(locations));
        // 1.6: the logo is private in the bucket; guests get a short-lived signed link to it with each page.
        var logoUrl = found.Value.LogoKey is { } logoKey && storage is { IsConfigured: true } ? storage.View(found.Value.Id, logoKey)?.Url : null;
        return (new CateringGuestBusiness(found.Value.Id, BrandOf(found.Value, logoUrl), locations.Value!.Select(l => new CateringGuestLocation(l.Id, l.Name, l.TimeZone, l.QuoteReplyTime,
            (l.Ordering ?? CateringOrderingSettings.Default).Styles, (l.Ordering ?? CateringOrderingSettings.Default).LeadHours)).ToList()), null);
    }

    /// <summary>The signed-in person's business, when the token names one they belong to (any role) or when SuperUser names X-Catering-Business.</summary>
    private Guid? MemberBusiness()
    {
        if (User.Identity?.IsAuthenticated != true) return null;
        var memberships = CateringMemberships.From(User);
        var header = Request.Headers[CateringAuthConstants.BusinessHeader].ToString();
        if (CateringMemberships.ActiveBusiness(header, memberships) is { } id
            && (memberships.ContainsKey(id) || CateringMemberships.IsSuperUser(User)))
            return id;
        return null;
    }

    /// <summary>The caller's active client sign-in at the active business, when they hold catering.client there.</summary>
    private async Task<CateringClientLogin?> SignedInClientAsync(CancellationToken ct)
    {
        if (active.BusinessId is not { } business || MemberBusiness() != business) return null;
        if (!CateringMemberships.From(User).TryGetValue(business, out var scopes) || !scopes.Contains(CateringAuthConstants.ClientScope)) return null;
        if (User.FindFirst("sub")?.Value is not { Length: > 0 } subject) return null;
        var login = await jobs.ClientLoginAsync(subject, ct);
        return login.Value is { Status: CateringClientStatuses.Active, CustomerId: not null } ok ? ok : null;
    }

    /// <summary>The business's only location, or the one the guest chose. With several and no choice, the guest is asked.</summary>
    private async Task<(Guid Id, IActionResult? Error)> LocationAsync(Guid? chosen, CancellationToken ct)
    {
        var guest = await GuestAsync(ct);
        if (guest.Error is not null) return (Guid.Empty, guest.Error);
        var locations = guest.Business!.Locations;
        if (locations.Count == 0) return (Guid.Empty, StatusCode(StatusCodes.Status503ServiceUnavailable, "This business has no location yet."));
        if (locations.Count == 1) return (locations[0].Id, null);
        return chosen is { } id && locations.Any(l => l.Id == id)
            ? (id, null)
            : (Guid.Empty, BadRequest("Choose a location."));
    }

    /// <summary>TenantBrand from the business row: its stored brand JSON where set, its name otherwise. Logos arrive with file storage (P1.5).</summary>
    public static TenantBrand BrandOf(CateringBusiness business, string? logoUrl = null)
    {
        static string? Read(JsonElement root, string name) =>
            root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(business.Brand) ? "{}" : business.Brand);
            var root = doc.RootElement;
            return new TenantBrand(Read(root, "displayName") ?? business.Name, logoUrl, Read(root, "accent"), business.ReplyToEmail, Read(root, "footerText"));
        }
        catch (JsonException)
        {
            return new TenantBrand(business.Name, logoUrl, null, business.ReplyToEmail, null);
        }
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
