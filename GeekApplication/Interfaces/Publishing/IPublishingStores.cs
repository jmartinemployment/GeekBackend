using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Publishing;

/// <summary>
/// geek_publishing.posts, one workspace at a time. Every method answers a Result: a request that cannot be right is refused
/// (invalid_request) before the database is touched, a missing row is not_found, and a database fault that is not one of those is
/// raised, not hidden.
/// </summary>
public interface IPostStore
{
    /// <summary>The workspace's posts, newest first; only those in <paramref name="status"/> when it is given.</summary>
    Task<Result<IReadOnlyList<Post>>> ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct = default);

    Task<Result<Post>> GetAsync(Guid workspaceId, Guid postId, CancellationToken ct = default);

    /// <summary>
    /// Writes a scheduled post: only a kind that is sent, through one of the workspace's connected accounts of the post's network, at a
    /// time still ahead. A conflict while the draft already has a post scheduled or being sent to that account.
    /// </summary>
    Task<Result<Post>> CreateAsync(Guid workspaceId, NewPostCommand command, CancellationToken ct = default);

    /// <summary>Deletes a scheduled post (unscheduling it), a failed one or a not sent one; a conflict for one being sent or sent.</summary>
    Task<Result<Post>> DeleteAsync(Guid workspaceId, Guid postId, CancellationToken ct = default);

    /// <summary>Moves a scheduled, failed, or not-sent post to a new future time, resetting failed/not_sent back to scheduled.</summary>
    Task<Result<Post>> RescheduleAsync(Guid workspaceId, Guid postId, ReschedulePostCommand command, CancellationToken ct = default) =>
        Task.FromResult(Result<Post>.Failure("Post rescheduling is unavailable.", StoreFailureCodes.InvalidRequest));
}

/// <summary>
/// The sender's side of geek_publishing.posts (GeekAPI's scheduler). Its calls name a post by id and carry no workspace: the sender
/// serves every workspace and reads the workspace off the post. Every write is compare-and-set on the post's state, its time and the
/// sender's claim, so a post is sent once.
/// </summary>
public interface IPostSendingStore
{
    /// <summary>Every post waiting for its time or being sent, soonest first.</summary>
    Task<Result<IReadOnlyList<SenderPost>>> ListForSenderAsync(CancellationToken ct = default);

    /// <summary>A scheduled post and its account's tokens, for preparing it before its time. Not found unless still scheduled for that time.</summary>
    Task<Result<PostForSending>> ReadScheduledAsync(Guid postId, ReadScheduledPostCommand command, CancellationToken ct = default);

    /// <summary>Keeps Meta's id for a Reel it was asked to prepare. A conflict when the post is gone or was prepared already.</summary>
    Task<Result<Post>> PrepareAsync(Guid postId, PreparePostCommand command, CancellationToken ct = default);

    /// <summary>
    /// One atomic move from scheduled to publishing, held for the whole send; a conflict when the post is not scheduled for that time.
    /// </summary>
    Task<Result<PostForSending>> ClaimAsync(Guid postId, ClaimPostCommand command, CancellationToken ct = default);

    /// <summary>Publishing to published or failed, by the sender holding the post; a conflict for any other.</summary>
    Task<Result<Post>> FinishAsync(Guid postId, FinishPostCommand command, CancellationToken ct = default);

    /// <summary>Fails every post whose sender's hold has lapsed; answers the posts failed.</summary>
    Task<Result<IReadOnlyList<Post>>> FailStaleAsync(FailStalePostsCommand command, CancellationToken ct = default);
}

/// <summary>
/// geek_publishing.connect_choices: a sign-in's offer of several accounts, held for its workspace to choose from. Every call first
/// deletes the choices that have lapsed, so a lapsed one is not found; taking a choice deletes it, so one is made once.
/// </summary>
public interface IConnectChoiceStore
{
    /// <summary>Holds a sealed offer for the workspace and answers it with its id.</summary>
    Task<Result<HeldConnectChoice>> HoldAsync(Guid workspaceId, HoldConnectChoiceCommand command, CancellationToken ct = default);

    /// <summary>The workspace's choice, still waiting; not found once it is made or has lapsed, or when it is another workspace's.</summary>
    Task<Result<HeldConnectChoice>> GetAsync(Guid workspaceId, Guid choiceId, CancellationToken ct = default);

    /// <summary>The workspace's choice, deleted as it is read, so only one caller gets it; not found as <see cref="GetAsync"/> is.</summary>
    Task<Result<HeldConnectChoice>> TakeAsync(Guid workspaceId, Guid choiceId, CancellationToken ct = default);
}

/// <summary>
/// geek_publishing.social_accounts. Workspace calls list, connect and disconnect one workspace's accounts and never carry tokens back.
/// The sender's calls read an account's tokens (ciphertext) by id, write renewed ones, and mark an account to be connected again.
/// </summary>
public interface ISocialAccountStore
{
    Task<Result<IReadOnlyList<SocialAccount>>> ListAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>
    /// Stores a connected account, or connects the workspace's own again. A conflict when the platform account is another workspace's:
    /// one platform account belongs to one workspace.
    /// </summary>
    Task<Result<SocialAccount>> ConnectAsync(Guid workspaceId, ConnectSocialAccountCommand command, CancellationToken ct = default);

    /// <summary>
    /// Stores a demo connection: no tokens, a platform id of <c>demo-</c> and a new uuid. A conflict unless the workspace is the demo
    /// account's (GeekAPI refuses before it asks, so this is the store's own guard).
    /// </summary>
    Task<Result<SocialAccount>> ConnectDemoAsync(Guid workspaceId, ConnectDemoAccountCommand command, CancellationToken ct = default);

    /// <summary>
    /// Deletes the account and its scheduled posts, in one transaction; their drafts stay. A conflict while one of its posts is being
    /// sent.
    /// </summary>
    Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default);

    /// <summary>The workspace's account with its tokens (ciphertext), for revoking them at the platform before a disconnect.</summary>
    Task<Result<SocialAccountTokens>> GetTokensAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default);

    /// <summary>The account's tokens (ciphertext), by id, for the sender.</summary>
    Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default);

    /// <summary>Writes renewed tokens if the account is unchanged since they were read; a conflict otherwise.</summary>
    Task<Result<SocialAccountTokens>> RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct = default);

    /// <summary>Marks the account to be connected again, saying why.</summary>
    Task<Result<SocialAccount>> MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct = default);

    /// <summary>
    /// Removes every account in geek_publishing authorized by <see cref="RemovePublishingAccountsByPlatformUserCommand.PlatformUserId"/>
    /// across workspaces (used by Meta Data Deletion and Deauthorize callbacks).
    /// </summary>
    Task<Result<RemovedPublishingAccounts>> RemoveByPlatformUserAsync(RemovePublishingAccountsByPlatformUserCommand command, CancellationToken ct = default);
}

/// <summary>
/// Shared daily YouTube API quota ledger (<c>geek_publishing.youtube_quota_ledger</c>), keyed by Pacific Time
/// day and workspace so one Cloud project never burns through its shared daily cap mid-upload.
/// </summary>
public interface IYouTubeQuotaStore
{
    /// <summary>
    /// Atomically checks project-wide and per-workspace daily caps and increments usage when under limit.
    /// Returns <see cref="YouTubeQuotaReservation.Reserved"/> = false when any cap would be exceeded.
    /// </summary>
    Task<Result<YouTubeQuotaReservation>> ReserveAsync(ReserveYouTubeQuotaCommand command, CancellationToken ct = default);

    /// <summary>Reads current usage for <paramref name="quotaDay"/> (project total and one workspace).</summary>
    Task<Result<YouTubeQuotaUsage>> GetUsageAsync(DateOnly quotaDay, Guid workspaceId, CancellationToken ct = default);
}
