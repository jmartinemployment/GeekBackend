using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SocialAccount = GeekApplication.Models.Publishing.SocialAccount;

namespace GeekAPI.Controllers.Publishing;

/// <summary>
/// The signed-in person's connected accounts (api/publishing/accounts). The workspace is always the one the person owns, found from the
/// token's subject, so a route can never name another workspace's accounts. A connect is started here, the platform sends the person to
/// the web app's callback page (the address the first GeekSocial app registered, <see cref="PublishingPlatformSettings.CallbackOf"/>), and
/// that page posts the code and the state to complete; a login that offers several accounts answers
/// them to choose from, with the id of the offer GeekRepository holds meanwhile. No answer ever carries a token, sealed or not. Without
/// Geek-Social-v2's account settings, or a platform's app, the routes that need them answer 503 not_configured. The demo account's
/// workspace takes demo connections only (<c>{platform}/demo</c>, which no other workspace may use): a real connect there is refused,
/// so a real account can never be held by it.
/// </summary>
[ApiController]
[Route("api/publishing/accounts")]
[Authorize(Policy = PublishingAuthConstants.ManagePolicy)]
public sealed class PublishingAccountsController(
    IWorkspaceStore workspaces,
    ISocialAccountStore accounts,
    AccountConnectService connect,
    PublishingPlatformSettings settings,
    IPublishSchedule publishing,
    IPublishingNotifier posts,
    IMediaStaging staging) : ControllerBase
{
    /// <summary>Whether a platform can be connected now, and why not when it cannot.</summary>
    public sealed record PlatformView(string Platform, bool Configured, string? Problem);

    /// <summary>The workspace's accounts (with each one's expiry and whether it renews), and which platforms can be connected.</summary>
    public sealed record AccountsView(IReadOnlyList<SocialAccount> Accounts, IReadOnlyList<PlatformView> Platforms);

    /// <summary>Where to send the person to sign in to the platform.</summary>
    public sealed record StartView(string AuthorizationUrl);

    /// <summary>What the web app's callback page received from the platform.</summary>
    public sealed record CompleteRequest(string? Code, string? State);

    /// <summary>The accounts the person chose from a login's offer, and the id of the held offer they were chosen from.</summary>
    public sealed record ChooseRequest(Guid? ChoiceId, IReadOnlyList<string>? PlatformAccountIds);

    /// <summary>A demo connection's name, as the screens show it.</summary>
    public sealed record DemoRequest(string? DisplayName);

    private const string DemoTakesDemoOnly =
        "The demo account takes demo connections only, so nothing it schedules can reach a real account. Add a demo connection instead.";

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!settings.Configured) return Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var listed = await accounts.ListAsync(workspace!.Id, ct);
        if (!listed.IsSuccess) return Failure(listed.Error, listed.ErrorCode);

        var platforms = SocialAccountPlatforms.All
            .Select(platform => connect.Unavailable(platform) is { } unavailable
                ? new PlatformView(platform, false, unavailable.Error)
                : new PlatformView(platform, true, null))
            .ToList();
        return Ok(new AccountsView(listed.Value!, platforms));
    }

    /// <summary>
    /// The platform's sign-in address for this workspace. 503 not_configured when the platform cannot be connected now; 403 in the demo
    /// account's workspace.
    /// </summary>
    [HttpPost("{platform}/connect/start")]
    public async Task<IActionResult> Start(string platform, CancellationToken ct)
    {
        if (connect.Unavailable(platform) is { } unavailable) return Failure(unavailable.Error, unavailable.Code);
        var (workspace, refusal) = await RealWorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var url = connect.Start(workspace!.Id, platform);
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
        var (workspace, refusal) = await RealWorkspaceAsync(ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure("Send the code and the state the platform returned.", StoreFailureCodes.InvalidRequest);

        return Answer(await connect.CompleteAsync(workspace!.Id, platform, request.Code, request.State, ct));
    }

    /// <summary>
    /// The code and state from a callback page that GeekAPI sends the platforms to (<see cref="PublishingPlatformSettings.CallbackOf"/>):
    /// <c>meta</c> (Facebook and Instagram), <c>linkedin</c>, <c>linkedin-profile</c> or <c>youtube</c>. The platform is read from the
    /// state GeekAPI signed, and must be one that returns to this callback; the sign-in then completes as <see cref="Complete"/> does, and
    /// the answer names the platform with what the sign-in came to.
    /// </summary>
    [HttpPost("callbacks/{callback}/complete")]
    public async Task<IActionResult> CompleteAtCallback(string callback, [FromBody] CompleteRequest? request, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var (workspace, refusal) = await RealWorkspaceAsync(ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure("Send the code and the state the platform returned.", StoreFailureCodes.InvalidRequest);

        return Answer(await connect.CompleteAtCallbackAsync(workspace!.Id, callback, request.Code, request.State, ct));
    }

    /// <summary>
    /// A held choice: the platform, the accounts offered (names and ids) and when it lapses. 404 once it is made or has lapsed, and for
    /// another workspace's.
    /// </summary>
    [HttpGet("choices/{choiceId:guid}")]
    public async Task<IActionResult> Choice(Guid choiceId, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        return Answer(await connect.ChoiceAsync(workspace!.Id, choiceId, ct));
    }

    /// <summary>Connects the accounts the person chose from the login's held offer, which is used up by it.</summary>
    [HttpPost("{platform}/connect/choose")]
    public async Task<IActionResult> Choose(string platform, [FromBody] ChooseRequest? request, CancellationToken ct)
    {
        if (connect.Unavailable(platform) is { } unavailable) return Failure(unavailable.Error, unavailable.Code);
        var (workspace, refusal) = await RealWorkspaceAsync(ct);
        if (refusal is not null) return refusal;
        if (request is null) return Failure("Send the accounts chosen and the offer they were chosen from.", StoreFailureCodes.InvalidRequest);

        return Answer(await connect.ChooseAsync(workspace!.Id, platform, request.ChoiceId, request.PlatformAccountIds, ct));
    }

    /// <summary>
    /// A demo connection for the demo account's workspace: a network and the name it is shown by, with no sign-in. It answers the account
    /// as the list shows it (<c>demo</c> true, never renewing, no expiry). 403 in any other workspace; 400 for an unknown platform or a
    /// name that is blank, longer than 255 characters or holds control characters.
    /// </summary>
    [HttpPost("{platform}/demo")]
    public async Task<IActionResult> ConnectDemo(string platform, [FromBody] DemoRequest? request, CancellationToken ct)
    {
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        return Answer(await connect.ConnectDemoAsync(workspace!, platform, request?.DisplayName, ct));
    }

    /// <summary>
    /// Disconnects one of the workspace's accounts and answers the scheduled posts deleted with it (their drafts stay), whose timers are dropped here and each of
    /// which is announced, and whether the platform was told to withdraw access. 409 while one of its posts is being sent, and then
    /// nothing is changed anywhere. The staging rule then runs for the files the deleted posts named; its outcome never changes this answer.
    /// </summary>
    [HttpDelete("{accountId:guid}")]
    public async Task<IActionResult> Disconnect(Guid accountId, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(PublishingPlatformSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;
        var workspaceId = workspace!.Id;

        var disconnected = await connect.DisconnectAsync(workspaceId, accountId, ct);
        if (disconnected.IsSuccess)
        {
            foreach (var postId in disconnected.Value!.RemovedPostIds)
            {
                publishing.Forget(postId);
                await posts.PostRemovedAsync(workspaceId, postId, ct);
            }

            await staging.ClearIfDoneAsync(workspaceId, disconnected.Value.RemovedMediaIds.Select(id => (Guid?)id), ct);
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
        _ => StoreAnswers.StatusFor(code),
    };

    private async Task<(Workspace? Workspace, IActionResult? Refusal)> WorkspaceAsync(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var owner) || owner == Guid.Empty)
            return (null, Failure("The token's subject is not a user id.", StoreFailureCodes.Forbidden));

        var workspace = await workspaces.GetByOwnerAsync(owner, ct);
        if (workspace.IsSuccess) return (workspace.Value!, null);
        return workspace.ErrorCode == StoreFailureCodes.NotFound
            ? (null, Failure("Create your Geek-Social-v2 workspace first.", StoreFailureCodes.Forbidden))
            : (null, Failure(workspace.Error, workspace.ErrorCode));
    }

    /// <summary>The person's workspace for a real connect: any but the demo account's, which is refused with 403.</summary>
    private async Task<(Workspace? Workspace, IActionResult? Refusal)> RealWorkspaceAsync(CancellationToken ct)
    {
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return (null, refusal);
        return workspace!.Demo ? (null, Failure(DemoTakesDemoOnly, StoreFailureCodes.Forbidden)) : (workspace, null);
    }

    private IActionResult Answer<T>(Result<T> result) => result.IsSuccess ? Ok(result.Value) : Failure(result.Error, result.ErrorCode);

    private ObjectResult Failure(string? error, string? code) =>
        StatusCode(StatusFor(code), new { error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error, code });
}
