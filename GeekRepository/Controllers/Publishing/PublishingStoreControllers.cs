using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Publishing;

/// <summary>
/// repo/publishing/posts: one workspace's posts. A post is written scheduled, as a copy of a draft; unscheduling deletes it, and so does
/// deleting a failed one. One being sent or sent stays.
/// </summary>
[ApiController]
[Route("repo/publishing/posts")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class PostsStoreController(IPostStore posts) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? status, [FromQuery] int limit = StoreLimits.DefaultListLimit, CancellationToken ct = default)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await posts.ListAsync(workspaceId, status, limit, ct));
    }

    [HttpGet("{postId:guid}")]
    public async Task<IActionResult> Get(Guid postId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await posts.GetAsync(workspaceId, postId, ct));
    }

    /// <summary>409 while the draft already has a post under way to that account, or the account must be connected again.</summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] NewPostCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A post") : ToAction(this, await posts.CreateAsync(workspaceId, command, ct));
    }

    /// <summary>The deleted post; 409 while it is being sent or once it is sent.</summary>
    [HttpDelete("{postId:guid}")]
    public async Task<IActionResult> Delete(Guid postId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await posts.DeleteAsync(workspaceId, postId, ct));
    }

    /// <summary>Moves a scheduled, failed, or not-sent post to a new future time; 409 while publishing or once published.</summary>
    [HttpPut("{postId:guid}/schedule")]
    public async Task<IActionResult> Reschedule(Guid postId, [FromBody] ReschedulePostCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A new schedule time") : ToAction(this, await posts.RescheduleAsync(workspaceId, postId, command, ct));
    }
}

/// <summary>repo/publishing/accounts: one workspace's connected accounts. A list never carries tokens; only GeekAPI's revoke reads them.</summary>
[ApiController]
[Route("repo/publishing/accounts")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class SocialAccountsStoreController(ISocialAccountStore accounts) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await accounts.ListAsync(workspaceId, ct));
    }

    /// <summary>409 when the platform account is another workspace's.</summary>
    [HttpPost]
    public async Task<IActionResult> Connect([FromBody] ConnectSocialAccountCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "An account") : ToAction(this, await accounts.ConnectAsync(workspaceId, command, ct));
    }

    /// <summary>A demo connection, no tokens; 409 unless the workspace is the demo account's.</summary>
    [HttpPost("demo")]
    public async Task<IActionResult> ConnectDemo([FromBody] ConnectDemoAccountCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A demo connection") : ToAction(this, await accounts.ConnectDemoAsync(workspaceId, command, ct));
    }

    [HttpGet("{accountId:guid}/tokens")]
    public async Task<IActionResult> Tokens(Guid accountId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await accounts.GetTokensAsync(workspaceId, accountId, ct));
    }

    /// <summary>The account deleted with its scheduled posts (their drafts stay); 409 while one of its posts is being sent.</summary>
    [HttpDelete("{accountId:guid}")]
    public async Task<IActionResult> Disconnect(Guid accountId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await accounts.DisconnectAsync(workspaceId, accountId, ct));
    }

    /// <summary>Deletes every geek_publishing account authorized by a platform user (Meta deletion/deauthorize callbacks).</summary>
    [HttpPost("remove-by-platform-user")]
    public async Task<IActionResult> RemoveByPlatformUser([FromBody] RemovePublishingAccountsByPlatformUserCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A removal request") : ToAction(this, await accounts.RemoveByPlatformUserAsync(command, ct));
}

/// <summary>
/// repo/publishing/connect-choices: a sign-in's offer of several accounts, held for one workspace to choose from. The offer is GeekAPI's
/// ciphertext; this side keeps it and never reads it. Every call deletes the lapsed choices first; taking a choice deletes it.
/// </summary>
[ApiController]
[Route("repo/publishing/connect-choices")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class ConnectChoicesStoreController(IConnectChoiceStore choices) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Hold([FromBody] HoldConnectChoiceCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A choice") : ToAction(this, await choices.HoldAsync(workspaceId, command, ct));
    }

    /// <summary>404 once the choice is made or has lapsed, and for another workspace's.</summary>
    [HttpGet("{choiceId:guid}")]
    public async Task<IActionResult> Get(Guid choiceId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await choices.GetAsync(workspaceId, choiceId, ct));
    }

    /// <summary>The choice, deleted as it is read: one caller gets it, any other 404.</summary>
    [HttpPost("{choiceId:guid}/take")]
    public async Task<IActionResult> Take(Guid choiceId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await choices.TakeAsync(workspaceId, choiceId, ct));
    }
}

/// <summary>
/// repo/publishing/sender: GeekAPI's Scheduler sending posts. Its calls name a post or an account by id and carry no workspace, because
/// the sender serves every workspace; every write is guarded by the post's state and time, or by the sender's claim.
/// </summary>
[ApiController]
[Route("repo/publishing/sender")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class PostSenderStoreController(IPostSendingStore posts, ISocialAccountStore accounts) : ControllerBase
{
    [HttpGet("posts")]
    public async Task<IActionResult> List(CancellationToken ct) =>
        ToAction(this, await posts.ListForSenderAsync(ct));

    [HttpPost("posts/{postId:guid}/read")]
    public async Task<IActionResult> Read(Guid postId, [FromBody] ReadScheduledPostCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "The post's time") : ToAction(this, await posts.ReadScheduledAsync(postId, command, ct));

    [HttpPost("posts/{postId:guid}/prepare")]
    public async Task<IActionResult> Prepare(Guid postId, [FromBody] PreparePostCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "The preparation") : ToAction(this, await posts.PrepareAsync(postId, command, ct));

    [HttpPost("posts/{postId:guid}/claim")]
    public async Task<IActionResult> Claim(Guid postId, [FromBody] ClaimPostCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A claim") : ToAction(this, await posts.ClaimAsync(postId, command, ct));

    [HttpPost("posts/{postId:guid}/finish")]
    public async Task<IActionResult> Finish(Guid postId, [FromBody] FinishPostCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "An outcome") : ToAction(this, await posts.FinishAsync(postId, command, ct));

    [HttpPost("posts/fail-stale")]
    public async Task<IActionResult> FailStale([FromBody] FailStalePostsCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A failure") : ToAction(this, await posts.FailStaleAsync(command, ct));

    [HttpGet("accounts/{accountId:guid}/tokens")]
    public async Task<IActionResult> Tokens(Guid accountId, CancellationToken ct) =>
        ToAction(this, await accounts.GetTokensForSenderAsync(accountId, ct));

    [HttpPost("accounts/{accountId:guid}/renew")]
    public async Task<IActionResult> RenewTokens(Guid accountId, [FromBody] RenewSocialAccountCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "The renewed tokens") : ToAction(this, await accounts.RenewAsync(accountId, command, ct));

    [HttpPost("accounts/{accountId:guid}/needs-reconnect")]
    public async Task<IActionResult> NeedsReconnect(Guid accountId, [FromBody] SocialAccountProblemCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "Why") : ToAction(this, await accounts.MarkNeedsReconnectAsync(accountId, command, ct));
}
