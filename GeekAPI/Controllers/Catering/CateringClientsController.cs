using System.Security.Claims;
using System.Text.RegularExpressions;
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
/// Clients (the portal), as staff see them: requests to approve with the account they order as, active clients to remove, and invitations
/// for an account's contacts. The catering.client role lives in GeekOAuth; it is granted only once the person is linked to an account, and
/// taken away when they are removed. Sales and admins.
/// </summary>
[ApiController]
[Route("api/catering/clients")]
[Authorize(Policy = CateringAuthConstants.SalesPolicy)]
public sealed partial class CateringClientsController(
    ICateringJobStore store,
    CateringBusinessContext active,
    CateringCustomers customers,
    IGeekOAuthCateringMemberships oauth,
    CateringMailer? mailer = null,
    ICateringBusinessStore? businesses = null) : ControllerBase
{
    private const string SignInUnreachable = "The sign-in service couldn't be reached, so nothing was changed. Try again in a moment.";

    [GeneratedRegex("^cus_[A-Za-z0-9_-]{1,80}$")]
    private static partial Regex CustomerId();

    public sealed record ApproveBody(string? CustomerId, string? ContactId);

    public sealed record InviteBody(string? Email, string? Name, string? CustomerId, string? ContactId);

    [HttpGet]
    public async Task<IActionResult> Roster(CancellationToken ct) => ToAction(await store.ClientRosterAsync(ct));

    /// <summary>
    /// Approve a request: as the account named, or as a new account made in Geek-Accounting from what the person entered. The role is granted
    /// in GeekOAuth first, so an approved client can always sign in.
    /// </summary>
    [PublishCateringChange("ClientChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("{userId}/approve")]
    public async Task<IActionResult> Approve(string userId, [FromBody] ApproveBody? body, CancellationToken ct)
    {
        var login = await store.ClientLoginAsync(userId, ct);
        if (!login.IsSuccess) return ToAction(login);
        var person = login.Value!;
        string customerId;
        string? contactId;
        if (!string.IsNullOrWhiteSpace(body?.CustomerId))
        {
            if (!CustomerId().IsMatch(body.CustomerId)) return BadRequest("That is not an account.");
            (customerId, contactId) = (body.CustomerId, string.IsNullOrWhiteSpace(body.ContactId) ? null : body.ContactId.Trim());
        }
        else
        {
            var made = await customers.ResolveAsync(new CateringCustomerChoice(null, null, person.Company ?? person.Name, person.Name, person.Email, person.Phone), ct);
            if (!made.IsSuccess) return ToAction(made);
            (customerId, contactId) = made.Value;
        }
        if (!await oauth.GrantClientAsync(active.BusinessId!.Value, userId, ct)) return StatusCode(StatusCodes.Status502BadGateway, SignInUnreachable);
        var decided = await store.DecideClientAsync(userId,
            new CateringClientDecisionCommand(CateringClientStatuses.Active, customerId, contactId, User.FindFirstValue("sub")), ct);
        // Mail never stops the approval: the person can also sign in from the caterer's link.
        if (decided.IsSuccess && person.Status == CateringClientStatuses.Pending && mailer is not null)
            await mailer.ClientApprovedAsync(active.BusinessId!.Value, person.Email, person.Name, ct);
        return ToAction(decided);
    }

    [PublishCateringChange("ClientChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("{userId}/decline")]
    public async Task<IActionResult> Decline(string userId, CancellationToken ct)
    {
        var login = await store.ClientLoginAsync(userId, ct);
        if (!login.IsSuccess) return ToAction(login);
        if (login.Value!.Status != CateringClientStatuses.Pending) return Conflict("Only a request waiting for approval can be declined. Remove an active client instead.");
        return ToAction(await store.DecideClientAsync(userId,
            new CateringClientDecisionCommand(CateringClientStatuses.Declined, null, null, User.FindFirstValue("sub")), ct));
    }

    /// <summary>Ends a client's access: the role goes from GeekOAuth (at their next token, within minutes), and the sign-in is marked removed.</summary>
    [HttpPost("{userId}/remove")]
    public async Task<IActionResult> Remove(string userId, CancellationToken ct)
    {
        var login = await store.ClientLoginAsync(userId, ct);
        if (!login.IsSuccess) return ToAction(login);
        if (!await oauth.RevokeClientAsync(active.BusinessId!.Value, userId, ct)) return StatusCode(StatusCodes.Status502BadGateway, SignInUnreachable);
        return ToAction(await store.DecideClientAsync(userId,
            new CateringClientDecisionCommand(CateringClientStatuses.Removed, null, null, User.FindFirstValue("sub")), ct));
    }

    /// <summary>Invites a contact of an account to sign in as that account. The link works once, for 14 days, for that email only.</summary>
    [HttpPost("invites")]
    public async Task<IActionResult> Invite([FromBody] InviteBody? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("An invitation is required.");
        if (body.CustomerId is null || !CustomerId().IsMatch(body.CustomerId)) return BadRequest("Choose the account they sign in to.");
        if (mailer is null) return StatusCode(StatusCodes.Status503ServiceUnavailable, "Email can't be sent right now, so no invitation was made.");
        var token = CateringClients.NewToken();
        var tokenHash = CateringClients.Hash(token);
        var invite = await store.InviteClientAsync(new CateringClientInviteCommand(body.Email ?? "", body.Name ?? "", body.CustomerId, body.ContactId,
            tokenHash, DateTime.UtcNow.AddDays(CateringClients.InviteDays), User.FindFirstValue("sub")), ct);
        if (!invite.IsSuccess) return ToAction(invite);
        if (businesses is not null)
            await businesses.RecordTokenBusinessAsync(tokenHash, "invite", active.BusinessId!.Value, ct);
        var sent = await mailer.ClientInviteAsync(active.BusinessId!.Value, invite.Value!.Email, invite.Value.Name, invite.Value.CustomerName, token, ct);
        return sent
            ? Created($"/api/catering/clients/invites/{invite.Value.Id}", invite.Value)
            : StatusCode(StatusCodes.Status502BadGateway, "The invitation was saved but its email was not sent. Withdraw it and try again.");
    }

    [HttpDelete("invites/{id:guid}")]
    public async Task<IActionResult> Withdraw(Guid id, CancellationToken ct)
    {
        var result = await store.RevokeClientInviteAsync(id, ct);
        return result.IsSuccess ? NoContent() : ToAction(result);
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
            CateringFailureCodes.NotConnected => StatusCode(StatusCodes.Status412PreconditionFailed, message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}

/// <summary>
/// Clients (the portal), as the client sees it: joining a caterer through its link (or an invitation), and their own sign-in once approved.
/// Joining needs only a GeekOAuth sign-in; the business comes from the link's slug through the host table.
/// </summary>
[ApiController]
[Route("api/catering/client")]
[Authorize]
public sealed class CateringClientController(
    ICateringJobStore store,
    ICateringBusinessStore businesses,
    CateringBusinessContext active,
    IGeekOAuthCateringMemberships oauth,
    CateringFileStorage? storage = null,
    ICateringPortalStore? portal = null) : ControllerBase
{
    public sealed record JoinBody(string? Name, string? Company, string? Phone, string? Invite);

    /// <summary>The person's standing at this business, with its brand: joined, waiting, or not yet asked (login null).</summary>
    public sealed record JoinStatus(Guid BusinessId, TenantBrand Brand, CateringClientLogin? Login);

    [HttpGet("join/{slug}")]
    public async Task<IActionResult> Status(string slug, CancellationToken ct)
    {
        var business = await BusinessAsync(slug, ct);
        if (business is null) return NotFound("No caterer has that link.");
        var login = User.FindFirstValue("sub") is { Length: > 0 } subject ? (await store.ClientLoginAsync(subject, ct)).Value : null;
        return Ok(new JoinStatus(business.Id, BrandOf(business), login));
    }

    /// <summary>
    /// Joins the caterer: with an invitation for the person's email, they are a client at once (the role is granted now and reaches them
    /// at their next sign-in); otherwise their request waits for staff.
    /// </summary>
    [PublishCateringChange("ClientChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("join/{slug}")]
    public async Task<IActionResult> Join(string slug, [FromBody] JoinBody? body, CancellationToken ct)
    {
        var business = await BusinessAsync(slug, ct);
        if (business is null) return NotFound("No caterer has that link.");
        if (User.FindFirstValue("sub") is not { Length: > 0 } subject) return Unauthorized();
        var invite = string.IsNullOrWhiteSpace(body?.Invite) ? null : CateringClients.Hash(body.Invite.Trim());
        var name = body?.Name ?? User.FindFirstValue("name") ?? "";
        var joined = await store.JoinClientAsync(new CateringClientJoinCommand(subject, User.FindFirstValue("email") ?? "", name, body?.Company, body?.Phone, invite), ct);
        if (!joined.IsSuccess)
        {
            var message = joined.Error ?? "You couldn't join right now.";
            return joined.ErrorCode switch
            {
                CateringFailureCodes.InvalidRequest => BadRequest(message),
                CateringFailureCodes.Conflict => Conflict(message),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
            };
        }
        if (joined.Value!.Activated && !await oauth.GrantClientAsync(business.Id, subject, ct))
            return StatusCode(StatusCodes.Status502BadGateway, "You're in, but the sign-in service couldn't be updated. Try again in a moment.");
        return Ok(new JoinStatus(business.Id, BrandOf(business), joined.Value.Login));
    }

    /// <summary>Opaque client invitation lookup (no tenant slug in URL): resolves business server-side via token_business_index.</summary>
    [HttpGet("invites/{code}")]
    public async Task<IActionResult> InviteStatus(string code, CancellationToken ct)
    {
        var business = await BusinessByInviteCodeAsync(code, ct);
        if (business is null) return NotFound("That invitation link is not valid.");
        var login = User.FindFirstValue("sub") is { Length: > 0 } subject ? (await store.ClientLoginAsync(subject, ct)).Value : null;
        return Ok(new JoinStatus(business.Id, BrandOf(business), login));
    }

    /// <summary>Accepts an opaque client invitation code: activates catering.client without any tenant slug in the URL.</summary>
    [PublishCateringChange("ClientChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("invites/{code}/accept")]
    public async Task<IActionResult> AcceptInvite(string code, [FromBody] JoinBody? body, CancellationToken ct)
    {
        var business = await BusinessByInviteCodeAsync(code, ct);
        if (business is null) return NotFound("That invitation link is not valid.");
        if (User.FindFirstValue("sub") is not { Length: > 0 } subject) return Unauthorized();
        var inviteHash = CateringClients.Hash(code.Trim());
        var name = body?.Name ?? User.FindFirstValue("name") ?? "";
        var joined = await store.JoinClientAsync(new CateringClientJoinCommand(subject, User.FindFirstValue("email") ?? "", name, body?.Company, body?.Phone, inviteHash), ct);
        if (!joined.IsSuccess)
        {
            var message = joined.Error ?? "You couldn't accept this invitation right now.";
            return joined.ErrorCode switch
            {
                CateringFailureCodes.InvalidRequest => BadRequest(message),
                CateringFailureCodes.Conflict => Conflict(message),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
            };
        }
        if (joined.Value!.Activated && !await oauth.GrantClientAsync(business.Id, subject, ct))
            return StatusCode(StatusCodes.Status502BadGateway, "You're in, but the sign-in service couldn't be updated. Try again in a moment.");
        return Ok(new JoinStatus(business.Id, BrandOf(business), joined.Value.Login));
    }

    private async Task<CateringBusiness?> BusinessByInviteCodeAsync(string code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 200) return null;
        var hash = CateringClients.Hash(code.Trim());
        var foundId = await businesses.FindBusinessByTokenHashAsync(hash, "invite", ct);
        if (!foundId.IsSuccess) return null;
        var found = await businesses.GetAsync(foundId.Value, ct);
        if (!found.IsSuccess) return null;
        active.BusinessId = found.Value!.Id;
        return found.Value;
    }

    /// <summary>The signed-in client's own sign-in at the active business: their account, and whether they may pay on invoice.</summary>
    [HttpGet("me")]
    [Authorize(Policy = CateringAuthConstants.ClientPolicy)]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        if (User.FindFirstValue("sub") is not { Length: > 0 } subject) return Unauthorized();
        var login = await store.ClientLoginAsync(subject, ct);
        return login.Value is { Status: CateringClientStatuses.Active } ok ? Ok(ok) : NotFound("You are not a client here.");
    }

    /// <summary>Company-wide order history for the signed-in client's linked customer account (for /my-orders).</summary>
    [HttpGet("orders")]
    [Authorize(Policy = CateringAuthConstants.ClientPolicy)]
    public async Task<IActionResult> MyOrders(CancellationToken ct)
    {
        if (User.FindFirstValue("sub") is not { Length: > 0 } subject) return Unauthorized();
        var login = await store.ClientLoginAsync(subject, ct);
        if (login.Value is not { Status: CateringClientStatuses.Active, CustomerId: { Length: > 0 } customerId })
            return NotFound("You are not an active client on this portal.");
        if (portal is null) return Ok(Array.Empty<CateringClientOrderSummary>());
        var orders = await portal.ListClientOrdersAsync(customerId, ct);
        return orders.IsSuccess ? Ok(orders.Value) : StatusCode(StatusCodes.Status503ServiceUnavailable, orders.Error);
    }

    /// <summary>The business at {slug}.{platform suffix}, made the active one so the store calls are scoped to it.</summary>
    private async Task<CateringBusiness?> BusinessAsync(string slug, CancellationToken ct)
    {
        var host = CateringBusinessRules.CanonicalHost(CateringBusinessRules.PlatformHost(slug?.Trim().ToLowerInvariant() ?? ""));
        if (host is null) return null;
        var found = await businesses.FindByHostAsync(host, ct);
        if (!found.IsSuccess) return null;
        active.BusinessId = found.Value!.Id;
        return found.Value;
    }

    private TenantBrand BrandOf(CateringBusiness business) =>
        CateringPublicController.BrandOf(business,
            business.LogoKey is { } key && storage is { IsConfigured: true } ? storage.View(business.Id, key)?.Url : null);
}
