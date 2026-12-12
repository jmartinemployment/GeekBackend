using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.HttpClients;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Settings › Geek-Accounting (blueprint P2.1): an admin connects the active business to their own Geek-Accounting workspace through
/// the consent handshake, sees which workspace it reaches, and disconnects it. Admins only.
/// </summary>
[ApiController]
[Route("api/catering/business/accounting")]
[Authorize(Policy = CateringAuthConstants.AdminPolicy)]
public sealed class CateringAccountingController(
    ICateringBusinessStore businesses,
    HttpAccountGoConnections connections,
    IAccountGoBooks books,
    CateringBusinessContext active,
    TimeProvider clock,
    GeekAPI.Services.Catering.CateringSecretProtector? secrets = null,
    IConfiguration? config = null,
    ILogger<CateringAccountingController>? logger = null,
    GeekAPI.Services.Catering.CateringCustomers? customers = null,
    ICateringLedgerStore? ledger = null,
    ICateringBooksEventStore? copy = null,
    GeekAPI.Services.Catering.CateringDeposits? deposits = null) : ControllerBase
{
    /// <summary>Moves deposits catering took before connecting into Geek-Accounting as receipts (Sprint 4.3); retry after a failure.</summary>
    [HttpPost("earlier-payments")]
    public async Task<IActionResult> SendEarlierPayments(CancellationToken ct)
    {
        if (deposits is null) return StatusCode(StatusCodes.Status503ServiceUnavailable, "Payments cannot be sent from here.");
        var sent = await deposits.SendEarlierAsync(ct);
        return sent.IsSuccess ? Ok(new { sent = sent.Value }) : Refused(sent.Error, sent.ErrorCode);
    }

    /// <summary>Fills the tax copy from Geek-Accounting's list (Sprint 4.2). Null when it worked; otherwise why not.</summary>
    private async Task<string?> SeedTaxesAsync(CancellationToken ct)
    {
        if (copy is null) return "The tax copy is not available.";
        var taxes = await books.ListTaxesAsync(ct);
        if (!taxes.IsSuccess) return taxes.Error;
        var seeded = await copy.SeedTaxesAsync(taxes.Value!
            .Select(t => new CateringBooksTax(t.Id, t.Name, t.Rate, t.IsActive, t.EffectiveFrom, t.RetiredFrom, t.ReplacedByTaxId)).ToList(), ct);
        return seeded.IsSuccess ? null : seeded.Error;
    }

    /// <summary>
    /// Settings › Tax (Sprint 4.2): each tax category and the Geek-Accounting tax it maps to. Opening it refreshes the tax copy from
    /// Geek-Accounting first; events keep it current after that.
    /// </summary>
    [HttpGet("tax-categories")]
    public async Task<IActionResult> TaxCategories(CancellationToken ct)
    {
        if (copy is null) return StatusCode(StatusCodes.Status503ServiceUnavailable, "The tax copy is not available.");
        var business = await businesses.GetAsync(active.BusinessId!.Value, ct);
        if (!business.IsSuccess) return Refused(business.Error, business.ErrorCode);
        if (business.Value!.Accounting is null) return StatusCode(StatusCodes.Status412PreconditionFailed, "Connect Geek-Accounting in Settings first.");
        if (await SeedTaxesAsync(ct) is { } failure)
            logger?.LogWarning("The tax copy of business {BusinessId} was not refreshed: {Error}", active.BusinessId, failure);
        var settings = await copy.TaxSettingsAsync(ct);
        return settings.IsSuccess ? Ok(settings.Value) : Refused(settings.Error, settings.ErrorCode);
    }

    /// <summary>Maps one tax category to a Geek-Accounting tax, or to none (Sprint 4.2).</summary>
    [HttpPut("tax-categories")]
    public async Task<IActionResult> SetTaxCategory([FromBody] SetCateringTaxCategoryCommand? body, CancellationToken ct)
    {
        if (copy is null) return StatusCode(StatusCodes.Status503ServiceUnavailable, "The tax copy is not available.");
        if (body is null) return BadRequest("A category is required.");
        var saved = await copy.SetTaxCategoryAsync(body, ct);
        return saved.IsSuccess ? Ok(saved.Value) : Refused(saved.Error, saved.ErrorCode);
    }

    /// <summary>EarlierCustomers: accounts and contacts from before customers lived in Geek-Accounting, still waiting to be brought over.</summary>
    public sealed record AccountingStatus(
        bool Configured, bool Connected, string? CompanyId, string? OrgSlug, string? OrgName, DateTime? ConnectedAt, string? DefaultTaxId,
        bool EventsOn, int EarlierCustomers = 0,
        /// <summary>Sprint 4.7: the consent the owner gave (2 allows the invoice lifecycle) and the one the connect screen asks for now.</summary>
        int? ConsentVersion = null, int? CurrentConsentVersion = null);

    public sealed record TaxBody(string? TaxId);

    public sealed record ConnectBody(string? ReturnUrl);

    public sealed record CompleteBody(string? RequestId);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var business = await businesses.GetAsync(active.BusinessId!.Value, ct);
        if (!business.IsSuccess) return Refused(business.Error, business.ErrorCode);
        var link = business.Value!.Accounting;
        var earlier = 0;
        if (ledger is not null && await ledger.ListLegacyPeopleAsync(ct) is { IsSuccess: true, Value: { } people })
            earlier = people.Accounts.Count + people.LooseContacts.Count;
        // Sprint 4.7: whether the owner approved the newer consent; Settings offers to approve again when not.
        AccountGoGrantState? grant = null;
        if (link is not null && books.IsConfigured && await books.GrantAsync(ct) is { IsSuccess: true } read) grant = read.Value;
        return Ok(new AccountingStatus(connections.IsConfigured, link is not null, link?.CompanyId, link?.OrgSlug, link?.OrgName, link?.ConnectedAt,
            link?.DefaultTaxId, link?.SubscriptionId is not null, earlier, grant?.ConsentVersion, grant?.CurrentConsentVersion));
    }

    /// <summary>
    /// Brings the business's earlier accounts and contacts into its Geek-Accounting workspace (P2.3). Connecting does this; this route
    /// finishes an import that stopped partway.
    /// </summary>
    [HttpPost("earlier-customers")]
    public async Task<IActionResult> ImportEarlierCustomers(CancellationToken ct)
    {
        if (customers is null) return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customers are not set up on GeekAPI.");
        var imported = await customers.ImportEarlierCustomersAsync(ct);
        return imported.IsSuccess ? await Get(ct) : Refused(imported.Error, imported.ErrorCode);
    }

    /// <summary>Opens a connect request in Geek-Accounting for this admin and answers the page they approve it on.</summary>
    [HttpPost("connect")]
    public async Task<IActionResult> Connect([FromBody] ConnectBody? body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body?.ReturnUrl) || !Uri.TryCreate(body.ReturnUrl, UriKind.Absolute, out _))
            return BadRequest("A return address is required.");
        var admin = User.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(admin)) return Forbid();
        var business = await businesses.GetAsync(active.BusinessId!.Value, ct);
        if (!business.IsSuccess) return Refused(business.Error, business.ErrorCode);
        var opened = await connections.OpenAsync(business.Value!.Id, business.Value.Name, admin, body.ReturnUrl, ct);
        return opened.IsSuccess ? Ok(new { approveUrl = opened.Value!.ApproveUrl, expiresAt = opened.Value.ExpiresAt }) : Refused(opened.Error, opened.ErrorCode);
    }

    /// <summary>
    /// After the admin returns: reads the request's outcome from Geek-Accounting (never from the browser) and, when it was approved for
    /// this business, records the workspace it was granted.
    /// </summary>
    [HttpPost("complete")]
    public async Task<IActionResult> Complete([FromBody] CompleteBody? body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body?.RequestId)) return BadRequest("The connect request is missing.");
        var status = await connections.StatusAsync(body.RequestId.Trim(), ct);
        if (!status.IsSuccess) return Refused(status.Error, status.ErrorCode);
        var request = status.Value!;
        if (request.BusinessId != active.BusinessId) return NotFound("That connect request is not for this business.");
        if (request.Status != "approved" || request.Workspace is not { } workspace)
        {
            return BadRequest(request.Status switch
            {
                "denied" => "The connection was declined in Geek-Accounting.",
                "expired" => "The connection request expired. Start it again.",
                _ => "The connection has not been approved in Geek-Accounting yet.",
            });
        }
        var admin = User.FindFirstValue("sub") ?? "";
        var saved = await businesses.SetAccountingLinkAsync(active.BusinessId!.Value,
            new CateringAccountingLink(workspace.CompanyId, workspace.Slug, workspace.Name, clock.GetUtcNow().UtcDateTime, admin), ct);
        if (!saved.IsSuccess) return Refused(saved.Error, saved.ErrorCode);
        await SubscribeAsync(workspace.Slug, ct);
        // Earlier accounts and contacts become customers in the workspace just connected. A failure leaves the rest waiting for a retry.
        if (customers is not null && await customers.ImportEarlierCustomersAsync(ct) is { IsSuccess: false } import)
            logger?.LogWarning("Earlier customers of business {BusinessId} were not all brought over: {Error}", active.BusinessId, import.Error);
        // Sprint 4.3: deposits taken before connecting become receipts in Geek-Accounting.
        if (deposits is not null && await deposits.SendEarlierAsync(ct) is { IsSuccess: false } earlier)
            logger?.LogWarning("Earlier payments of business {BusinessId} were not all sent: {Error}", active.BusinessId, earlier.Error);
        // Sprint 4.2: the workspace's taxes, so jobs can take them before the first tax.changed event.
        if (await SeedTaxesAsync(ct) is { } taxFailure)
            logger?.LogWarning("The taxes of business {BusinessId} were not copied: {Error}", active.BusinessId, taxFailure);
        return await Get(ct);
    }

    /// <summary>Subscribes again, for a business connected before events were set up or whose subscription was lost (P2.2).</summary>
    [HttpPost("events")]
    public async Task<IActionResult> Subscribe(CancellationToken ct)
    {
        var business = await businesses.GetAsync(active.BusinessId!.Value, ct);
        if (!business.IsSuccess) return Refused(business.Error, business.ErrorCode);
        if (business.Value!.Accounting is not { } link) return BadRequest("Connect this business to Geek-Accounting first.");
        var failure = await SubscribeAsync(link.OrgSlug, ct);
        return failure is null ? await Get(ct) : BadRequest(failure);
    }

    /// <summary>
    /// Registers GeekAPI's endpoint for this business with Geek-Accounting and keeps the signing secret sealed. A connection still stands
    /// when this fails; the status then shows events are off, and Settings can subscribe again.
    /// </summary>
    private async Task<string?> SubscribeAsync(string orgSlug, CancellationToken ct)
    {
        var business = active.BusinessId!.Value;
        var publicApi = config?["CATERING_PUBLIC_API_URL"]?.TrimEnd('/');
        if (secrets is not { IsConfigured: true } || string.IsNullOrWhiteSpace(publicApi))
            return "Events are not set up on GeekAPI (CATERING_SECRETS_KEY and CATERING_PUBLIC_API_URL).";
        var subscribed = await connections.SubscribeAsync(business, orgSlug, $"{publicApi}/api/catering/accounting/events/{business:D}", ct);
        if (!subscribed.IsSuccess)
        {
            logger?.LogWarning("Geek-Accounting did not subscribe business {BusinessId}: {Error}", business, subscribed.Error);
            return subscribed.Error;
        }
        var stored = await businesses.SetAccountingSubscriptionAsync(business, subscribed.Value.SubscriptionId, secrets.Seal(business, subscribed.Value.Secret), ct);
        return stored.IsSuccess ? null : stored.Error;
    }

    /// <summary>The connected workspace's taxes, to choose the default a taxed job's lines carry.</summary>
    [HttpGet("taxes")]
    public async Task<IActionResult> Taxes(CancellationToken ct)
    {
        var taxes = await books.ListTaxesAsync(ct);
        return taxes.IsSuccess ? Ok(taxes.Value) : Refused(taxes.Error, taxes.ErrorCode);
    }

    /// <summary>Sets the default tax, which must be an active tax of the connected workspace; null clears it.</summary>
    [HttpPut("tax")]
    public async Task<IActionResult> SetTax([FromBody] TaxBody? body, CancellationToken ct)
    {
        var taxId = string.IsNullOrWhiteSpace(body?.TaxId) ? null : body.TaxId.Trim();
        if (taxId is not null)
        {
            var taxes = await books.ListTaxesAsync(ct);
            if (!taxes.IsSuccess) return Refused(taxes.Error, taxes.ErrorCode);
            if (!taxes.Value!.Any(x => x.Id == taxId && x.IsActive))
                return BadRequest("That tax is not an active tax of this business's Geek-Accounting workspace.");
        }
        var saved = await businesses.SetAccountingTaxAsync(active.BusinessId!.Value, taxId, ct);
        return saved.IsSuccess ? await Get(ct) : Refused(saved.Error, saved.ErrorCode);
    }

    /// <summary>Revokes the grant in Geek-Accounting, then forgets the workspace here.</summary>
    [HttpDelete]
    public async Task<IActionResult> Disconnect(CancellationToken ct)
    {
        var business = await businesses.GetAsync(active.BusinessId!.Value, ct);
        if (!business.IsSuccess) return Refused(business.Error, business.ErrorCode);
        if (business.Value!.Accounting is { } link)
        {
            var revoked = await connections.RevokeAsync(business.Value.Id, link.OrgSlug, ct);
            if (!revoked.IsSuccess) return Refused(revoked.Error, revoked.ErrorCode);
        }
        var cleared = await businesses.SetAccountingLinkAsync(business.Value.Id, null, ct);
        return cleared.IsSuccess ? await Get(ct) : Refused(cleared.Error, cleared.ErrorCode);
    }

    private ObjectResult Refused(string? error, string? code)
    {
        var message = string.IsNullOrWhiteSpace(error) ? "Geek-Accounting could not be reached." : error;
        return code switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}
