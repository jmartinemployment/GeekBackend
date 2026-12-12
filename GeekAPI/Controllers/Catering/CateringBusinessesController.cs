using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.HttpClients;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Geek-Cater businesses (P1.1, P1.2). Any signed-in person may create one and becomes its catering.admin. Their businesses come from
/// the token's catering_membership claims, so the list needs no call to GeekOAuth.
/// </summary>
[ApiController]
[Route("api/catering/businesses")]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class CateringBusinessesController(
    ICateringBusinessStore store,
    IGeekOAuthCateringMemberships memberships,
    ILogger<CateringBusinessesController> logger) : ControllerBase
{
    public sealed record MyBusiness(Guid Id, string Name, string Slug, IReadOnlyList<string> Scopes);

    /// <summary>
    /// Creates the business and its first location, then records the caller as catering.admin in GeekOAuth. When GeekOAuth fails, the
    /// business is removed again so none is left without an owner, and the answer is 503. The caller's next token carries the new
    /// membership; the web app forces that renewal at once.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] ProvisionCateringBusinessCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A business is required.");
        var userId = User.FindFirstValue("sub");
        if (string.IsNullOrEmpty(userId)) return Forbid();

        var created = await store.ProvisionAsync(command, ct);
        if (!created.IsSuccess)
        {
            return created.ErrorCode switch
            {
                CateringFailureCodes.InvalidRequest => BadRequest(created.Error),
                CateringFailureCodes.Conflict => Conflict(created.Error),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, created.Error),
            };
        }

        var business = created.Value!.Business;
        if (!await memberships.GrantAsync(business.Id, userId, [CateringAuthConstants.AdminScope], ct))
        {
            var undone = await store.DeleteUnusedAsync(business.Id, CancellationToken.None);
            if (!undone.IsSuccess)
                logger.LogCritical("Business {BusinessId} was created but neither its owner was recorded nor the business removed: {Error}", business.Id, undone.Error);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "The business could not be created. Nothing was saved. Try again.");
        }
        return Created($"/api/catering/businesses/{business.Id}", created.Value);
    }

    /// <summary>The businesses in the caller's token, with the scopes they hold in each, for the business switcher and the nav.</summary>
    [HttpGet("mine")]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        var held = CateringMemberships.From(User);
        if (held.Count == 0) return Ok(Array.Empty<MyBusiness>());
        var found = await store.GetManyAsync(held.Keys.ToList(), ct);
        if (!found.IsSuccess) return StatusCode(StatusCodes.Status503ServiceUnavailable, found.Error);
        return Ok(found.Value!.Select(b => new MyBusiness(b.Id, b.Name, b.Slug, held[b.Id].Order(StringComparer.Ordinal).ToList())));
    }
}
