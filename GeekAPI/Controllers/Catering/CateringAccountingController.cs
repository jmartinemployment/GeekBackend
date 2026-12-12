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
    TimeProvider clock) : ControllerBase
{
    public sealed record AccountingStatus(
        bool Configured, bool Connected, string? CompanyId, string? OrgSlug, string? OrgName, DateTime? ConnectedAt, string? DefaultTaxId);

    public sealed record TaxBody(string? TaxId);

    public sealed record ConnectBody(string? ReturnUrl);

    public sealed record CompleteBody(string? RequestId);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var business = await businesses.GetAsync(active.BusinessId!.Value, ct);
        if (!business.IsSuccess) return Refused(business.Error, business.ErrorCode);
        var link = business.Value!.Accounting;
        return Ok(new AccountingStatus(connections.IsConfigured, link is not null, link?.CompanyId, link?.OrgSlug, link?.OrgName, link?.ConnectedAt,
            link?.DefaultTaxId));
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
        return saved.IsSuccess ? await Get(ct) : Refused(saved.Error, saved.ErrorCode);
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
