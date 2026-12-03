using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Controllers.Repurposing;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SocialAccount = GeekApplication.Models.Repurposing.SocialAccount;

namespace GeekAPI.Controllers.Publishing;

/// <summary>
/// The signed-in person's connected accounts (api/publishing/accounts). The tenant is always the one the person owns, found from the
/// token's subject, so a route can never name another tenant's accounts. A connect is started here, the platform sends the person to
/// the web app's callback page, and that page posts the code and the state to complete; a login that offers several accounts answers
/// them to choose from, with the id of the offer GeekRepository holds meanwhile. No answer ever carries a token, sealed or not. Without
/// Geek-Social-v2's account settings, or a platform's app, the routes that need them answer 503 not_configured.
/// </summary>
[ApiController]
[Route("api/publishing/accounts")]
[Authorize(Policy = RepurposingAuthConstants.ManagePolicy)]
public sealed class PublishingAccountsController(
    IRepurposingTenantStore tenants,
    ISocialAccountStore accounts,
    AccountConnectService connect,
    PublishingPlatformSettings settings,
    IPublishSchedule publishing,
    IPublishingNotifier posts) : ControllerBase
{
    /// <summary>Whether a platform can be connected now, and why not when it cannot.</summary>
    public sealed record PlatformView(string Platform, bool Configured, string? Problem);

    /// <summary>The tenant's accounts (with each one's expiry and whether it renews), and which platforms can be connected.</summary>
    public sealed record AccountsView(IReadOnlyList<SocialAccount> Accounts, IReadOnlyList<PlatformView> Platforms);

    /// <summary>Where to send the person to sign in to the platform.</summary>
    public sealed record StartView(string AuthorizationUrl);

    /// <summary>What the web app's callback page received from the platform.</summary>
    public sealed record CompleteRequest(string? Code, string? State);

    /// <summary>The accounts the person chose from a login's offer, and the id of the held offer they were chosen from.</summary>
    public sealed record ChooseRequest(Guid? ChoiceId, IReadOnlyList<string>? PlatformAccountIds);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!settings.Configured) return Failure(PublishingPlatformSettings.Unconfigured, RepurposingFailureCodes.NotConfigured);
        var (tenantId, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;

        var listed = await accounts.ListAsync(tenantId, ct);
        if (!listed.IsSuccess) return Failure(listed.Error, listed.ErrorCode);

        var platforms = SocialAccountPlatforms.All
            .Select(platform => connect.Unavailable(platform) is { } unavailable
                ? new PlatformView(platform, false, unavailable.Error)
                : new PlatformView(platform, true, null))
            .ToList();
        return Ok(new AccountsView(listed.Value!, platforms));
    }

    /// <summary>The platform's sign-in address for this workspace. 503 not_configured when the platform cannot be connected now.</summary>
    [HttpPost("{platform}/connect/start")]
    public async Task<IActionResult> Start(string platform, CancellationToken ct)
    {
        if (connect.Unavailable(platform) is { } unavailable) return Failure(unavailable.Error, unavailable.Code);
        var (tenantId, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;

        var url = connect.Start(tenantId, platform);
        return url.IsSuccess ? Ok(new StartView(url.Value!.AbsoluteUri)) : Failure(url.Error, url.ErrorCode);
    }

    /// <summary>
    /// The callback page's code and state, traded for the login's accounts: the account connected, or the accounts to choose from. A
    /// refusal from the platform is answered with its own words and code.
    /// </summary>
    [HttpPost("{platform}/connect/complete")]
    public async Task<IActionResult> Complete(string platform, [FromBody] CompleteRequest? request, CancellationToken ct)
    {
        if (connect.Unavailable(platform) is { } unavailable) return Failure(unavailable.Error, unavailable.Code);
        var (tenantId, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure("Send the code and the state the platform returned.", RepurposingFailureCodes.InvalidRequest);

        return Answer(await connect.CompleteAsync(tenantId, platform, request.Code, request.State, ct));
    }

    /// <summary>
    /// A held choice: the platform, the accounts offered (names and ids) and when it lapses. 404 once it is made or has lapsed, and for
    /// another workspace's.
    /// </summary>
    [HttpGet("choices/{choiceId:guid}")]
    public async Task<IActionResult> Choice(Guid choiceId, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(PublishingPlatformSettings.Unconfigured, RepurposingFailureCodes.NotConfigured);
        var (tenantId, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;

        return Answer(await connect.ChoiceAsync(tenantId, choiceId, ct));
    }

    /// <summary>Connects the accounts the person chose from the login's held offer, which is used up by it.</summary>
    [HttpPost("{platform}/connect/choose")]
    public async Task<IActionResult> Choose(string platform, [FromBody] ChooseRequest? request, CancellationToken ct)
    {
        if (connect.Unavailable(platform) is { } unavailable) return Failure(unavailable.Error, unavailable.Code);
        var (tenantId, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure("Send the accounts chosen and the offer they were chosen from.", RepurposingFailureCodes.InvalidRequest);

        return Answer(await connect.ChooseAsync(tenantId, platform, request.ChoiceId, request.PlatformAccountIds, ct));
    }

    /// <summary>
    /// Disconnects one of the workspace's accounts and answers the posts moved back to draft, whose timers are dropped here and each of
    /// which is announced, and whether the platform was told to withdraw access. 409 while one of its posts is being sent, and then
    /// nothing is changed anywhere.
    /// </summary>
    [HttpDelete("{accountId:guid}")]
    public async Task<IActionResult> Disconnect(Guid accountId, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(PublishingPlatformSettings.Unconfigured, RepurposingFailureCodes.NotConfigured);
        var (tenantId, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;

        var disconnected = await connect.DisconnectAsync(tenantId, accountId, ct);
        if (disconnected.IsSuccess)
        {
            foreach (var postId in disconnected.Value!.UnscheduledPostIds)
            {
                publishing.Forget(postId);
                await posts.PostUpdatedAsync(tenantId, postId, HeldPostStatuses.Draft, ct);
            }
        }

        return Answer(disconnected);
    }

    /// <summary>
    /// The HTTP status a failure is answered with. GeekAPI's and GeekRepository's codes as the other repurposing routes answer them; a
    /// platform's refusal or outage is 502, its throttling 429. A code nobody named is 503, never a quiet success.
    /// </summary>
    internal static int StatusFor(string? code) => code switch
    {
        SocialFailureCodes.RateLimited => StatusCodes.Status429TooManyRequests,
        SocialFailureCodes.TokenInvalid
            or SocialFailureCodes.PlatformRejected
            or SocialFailureCodes.PlatformUnavailable
            or SocialFailureCodes.OutcomeUnknown
            or SocialFailureCodes.NotSupported => StatusCodes.Status502BadGateway,
        _ => RepurposingController.StatusFor(code),
    };

    private async Task<(Guid TenantId, IActionResult? Refusal)> TenantAsync(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var owner) || owner == Guid.Empty)
            return (Guid.Empty, Failure("The token's subject is not a user id.", RepurposingFailureCodes.Forbidden));

        var tenant = await tenants.GetByOwnerAsync(owner, ct);
        if (tenant.IsSuccess) return (tenant.Value!.Id, null);
        return tenant.ErrorCode == RepurposingFailureCodes.NotFound
            ? (Guid.Empty, Failure("Create your Geek-Social-v2 workspace first.", RepurposingFailureCodes.Forbidden))
            : (Guid.Empty, Failure(tenant.Error, tenant.ErrorCode));
    }

    private IActionResult Answer<T>(Result<T> result) => result.IsSuccess ? Ok(result.Value) : Failure(result.Error, result.ErrorCode);

    private ObjectResult Failure(string? error, string? code) =>
        StatusCode(StatusFor(code), new { error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error, code });
}
