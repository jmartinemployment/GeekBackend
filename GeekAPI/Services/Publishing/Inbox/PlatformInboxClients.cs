using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using PublishingSocialAccount = GeekApplication.Models.Publishing.SocialAccount;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;

namespace GeekAPI.Services.Publishing.Inbox;

/// <summary>Result of pulling recent comments for one connected account on demand.</summary>
public sealed record PlatformInboxResyncResult(
    bool Success,
    IReadOnlyList<UpsertInboxMessageCommand> Messages,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool AuthRefused = false)
{
    public static PlatformInboxResyncResult Ok(IReadOnlyList<UpsertInboxMessageCommand> messages) =>
        new(true, messages);

    public static PlatformInboxResyncResult Fail(string errorCode, string errorMessage, bool authRefused = false) =>
        new(false, [], errorCode, errorMessage, authRefused);
}

/// <summary>Result of dispatching one human-approved reply to an external platform.</summary>
public sealed record PlatformInboxReplyResult(
    bool Success,
    string? ExternalMessageId = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool AuthRefused = false)
{
    public static PlatformInboxReplyResult Ok(string externalMessageId) => new(true, externalMessageId);

    public static PlatformInboxReplyResult Fail(string errorCode, string errorMessage, bool authRefused = false) =>
        new(false, null, errorCode, errorMessage, authRefused);
}

/// <summary>On-demand comment reader and reply dispatcher for one platform (outbound clients have loggers stripped).</summary>
public interface IPlatformInboxClient
{
    bool Supports(string accountPlatform);

    Task<PlatformInboxResyncResult> ResyncAsync(PublishingSocialAccount account, CancellationToken ct);

    Task<PlatformInboxReplyResult> SendReplyAsync(InboxThread thread, string replyText, CancellationToken ct);
}

/// <summary>Shared helper for recording read/write auth refusals cleanly across all inbox clients.</summary>
public sealed class InboxPlatformFailureHandler(
    ISocialAccountStore accounts,
    IPublishingStepFailureStore stepFailures,
    IPublishingNotifier notifier,
    TimeProvider clock,
    ILogger<InboxPlatformFailureHandler> logger)
{
    public async Task HandleFailureAsync(
        Guid workspaceId, Guid accountId, string stepName, string? errorCode, string? errorMessage, bool authRefused, CancellationToken ct)
    {
        var code = string.IsNullOrWhiteSpace(errorCode) ? SocialFailureCodes.PlatformUnavailable : errorCode;
        var reason = string.IsNullOrWhiteSpace(errorMessage) ? "Platform inbox request failed." : errorMessage.Trim();

        if (authRefused && accountId != Guid.Empty)
        {
            var marked = await accounts.MarkNeedsReconnectAsync(accountId, new SocialAccountProblemCommand(reason), ct).ConfigureAwait(false);
            if (marked.IsSuccess)
                await notifier.AccountUpdatedAsync(workspaceId, accountId, SocialAccountStatuses.NeedsReconnect, ct).ConfigureAwait(false);
            else
                logger.LogError("Could not mark account {AccountId} needs_reconnect after inbox failure: {Code}", accountId, marked.ErrorCode);
        }

        var recorded = await stepFailures.RecordAsync(
            new RecordPublishingStepFailureCommand(workspaceId, stepName, code, clock.GetUtcNow()), ct).ConfigureAwait(false);
        if (!recorded.IsSuccess)
            logger.LogWarning("Could not record inbox step failure {Step} ({Code}): {Error}", stepName, code, recorded.Error);
    }
}

/// <summary>
/// Meta Graph v27.0 inbox client (logger-stripped <see cref="MetaGraphClient"/>).
/// Supports on-demand Facebook Page and Instagram comment resync and reply dispatch
/// (<c>POST /{comment-id}/comments</c> for Facebook, <c>POST /{ig-comment-id}/replies</c> for Instagram).
/// </summary>
public sealed class MetaInboxClient(
    AccountTokenProvider tokens,
    MetaGraphClient graph) : IPlatformInboxClient
{
    public bool Supports(string accountPlatform) =>
        accountPlatform is SocialAccountPlatforms.Facebook or SocialAccountPlatforms.Instagram;

    public async Task<PlatformInboxResyncResult> ResyncAsync(PublishingSocialAccount account, CancellationToken ct)
    {
        var usable = await tokens.GetAsync(account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
        {
            var authRefused = MetaGraphClient.IsAuthOrPermissionRefusal(usable.ErrorCode, usable.Error)
                || usable.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformInboxResyncResult.Fail(usable.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, usable.Error!, authRefused);
        }

        var token = usable.Value!.AccessToken;
        var collected = new List<UpsertInboxMessageCommand>();

        if (account.Platform == SocialAccountPlatforms.Instagram)
        {
            var mediaList = await graph.GetAsync(
                $"{account.PlatformAccountId}/media",
                token,
                [new("fields", "id,timestamp,comments.limit(25){id,text,timestamp,username,from}") , new("limit", "10")],
                ct).ConfigureAwait(false);
            if (!mediaList.IsSuccess)
            {
                return PlatformInboxResyncResult.Fail(
                    mediaList.ErrorCode ?? SocialFailureCodes.PlatformUnavailable,
                    mediaList.Error!,
                    MetaGraphClient.IsAuthOrPermissionRefusal(mediaList.ErrorCode, mediaList.Error));
            }

            if (mediaList.Value.ValueKind == JsonValueKind.Object
                && mediaList.Value.TryGetProperty("data", out var items)
                && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var media in items.EnumerateArray())
                {
                    var mediaId = Str(media, "id");
                    if (string.IsNullOrWhiteSpace(mediaId)) continue;
                    if (!media.TryGetProperty("comments", out var commentsObj)
                        || commentsObj.ValueKind != JsonValueKind.Object
                        || !commentsObj.TryGetProperty("data", out var comments)
                        || comments.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var comment in comments.EnumerateArray())
                    {
                        var commentId = Str(comment, "id");
                        if (string.IsNullOrWhiteSpace(commentId)) continue;
                        var fromId = comment.TryGetProperty("from", out var fromEl) ? Str(fromEl, "id") : null;
                        var username = Str(comment, "username") ?? (comment.TryGetProperty("from", out var f2) ? Str(f2, "username") : null);
                        var isOwn = string.Equals(fromId, account.PlatformAccountId, StringComparison.Ordinal);
                        collected.Add(new UpsertInboxMessageCommand(
                            account.Id,
                            InboxPlatforms.Instagram,
                            ExternalThreadId: commentId,
                            ExternalMessageId: commentId,
                            Direction: isOwn ? InboxMessageDirections.Outbound : InboxMessageDirections.Inbound,
                            ExternalPostId: mediaId,
                            AuthorExternalId: fromId,
                            AuthorDisplayName: username,
                            AuthorHeadline: null,
                            BodyText: Str(comment, "text"),
                            CreatedAtPlatform: ParseTimestamp(Str(comment, "timestamp"))));
                    }
                }
            }

            return PlatformInboxResyncResult.Ok(collected);
        }

        // Facebook Page feed comments
        var feed = await graph.GetAsync(
            $"{account.PlatformAccountId}/feed",
            token,
            [new("fields", "id,comments.limit(25){id,message,created_time,from{id,name}}"), new("limit", "10")],
            ct).ConfigureAwait(false);
        if (!feed.IsSuccess)
        {
            return PlatformInboxResyncResult.Fail(
                feed.ErrorCode ?? SocialFailureCodes.PlatformUnavailable,
                feed.Error!,
                MetaGraphClient.IsAuthOrPermissionRefusal(feed.ErrorCode, feed.Error));
        }

        if (feed.Value.ValueKind == JsonValueKind.Object
            && feed.Value.TryGetProperty("data", out var posts)
            && posts.ValueKind == JsonValueKind.Array)
        {
            foreach (var post in posts.EnumerateArray())
            {
                var postId = Str(post, "id");
                if (string.IsNullOrWhiteSpace(postId)) continue;
                if (!post.TryGetProperty("comments", out var commentsObj)
                    || commentsObj.ValueKind != JsonValueKind.Object
                    || !commentsObj.TryGetProperty("data", out var comments)
                    || comments.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var comment in comments.EnumerateArray())
                {
                    var commentId = Str(comment, "id");
                    if (string.IsNullOrWhiteSpace(commentId)) continue;
                    var fromId = comment.TryGetProperty("from", out var fromEl) ? Str(fromEl, "id") : null;
                    var fromName = comment.TryGetProperty("from", out var fromEl2) ? Str(fromEl2, "name") : null;
                    var isOwn = string.Equals(fromId, account.PlatformAccountId, StringComparison.Ordinal);
                    collected.Add(new UpsertInboxMessageCommand(
                        account.Id,
                        InboxPlatforms.Facebook,
                        ExternalThreadId: commentId,
                        ExternalMessageId: commentId,
                        Direction: isOwn ? InboxMessageDirections.Outbound : InboxMessageDirections.Inbound,
                        ExternalPostId: postId,
                        AuthorExternalId: fromId,
                        AuthorDisplayName: fromName,
                        AuthorHeadline: null,
                        BodyText: Str(comment, "message"),
                        CreatedAtPlatform: ParseTimestamp(Str(comment, "created_time"))));
                }
            }
        }

        return PlatformInboxResyncResult.Ok(collected);
    }

    public async Task<PlatformInboxReplyResult> SendReplyAsync(InboxThread thread, string replyText, CancellationToken ct)
    {
        var usable = await tokens.GetAsync(thread.AccountId, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
        {
            var authRefused = MetaGraphClient.IsAuthOrPermissionRefusal(usable.ErrorCode, usable.Error)
                || usable.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformInboxReplyResult.Fail(usable.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, usable.Error!, authRefused);
        }

        var path = thread.Platform == InboxPlatforms.Instagram
            ? $"{thread.ExternalThreadId.Trim()}/replies"
            : $"{thread.ExternalThreadId.Trim()}/comments";

        var sent = await graph.PostWriteAsync(
            path,
            usable.Value!.AccessToken,
            [new("message", replyText)],
            ct).ConfigureAwait(false);

        if (!sent.IsSuccess)
        {
            return PlatformInboxReplyResult.Fail(
                sent.ErrorCode ?? SocialFailureCodes.PlatformUnavailable,
                sent.Error!,
                MetaGraphClient.IsAuthOrPermissionRefusal(sent.ErrorCode, sent.Error));
        }

        var externalId = Str(sent.Value, "id");
        if (string.IsNullOrWhiteSpace(externalId))
            return PlatformInboxReplyResult.Fail(SocialFailureCodes.OutcomeUnknown, "Meta accepted the reply but returned no comment id.");

        return PlatformInboxReplyResult.Ok(externalId);
    }

    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static DateTimeOffset ParseTimestamp(string? raw) =>
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUniversalTime()
            : DateTimeOffset.UtcNow;
}

/// <summary>
/// LinkedIn Organization inbox client (<c>Linkedin-Version: 202610</c> via logger-stripped <see cref="LinkedInClient"/>).
/// Explicitly refuses <c>linkedin_member</c> as publish-only (<c>r_member_social</c> is closed).
/// </summary>
public sealed class LinkedInInboxClient(
    AccountTokenProvider tokens,
    LinkedInClient linkedIn,
    IPostStore posts) : IPlatformInboxClient
{
    public const string MemberRefusalMessage = "LinkedIn member accounts are publish-only: r_member_social is closed.";

    public bool Supports(string accountPlatform) =>
        accountPlatform is SocialAccountPlatforms.LinkedInOrganization or SocialAccountPlatforms.LinkedInMember;

    public async Task<PlatformInboxResyncResult> ResyncAsync(PublishingSocialAccount account, CancellationToken ct)
    {
        if (account.Platform == SocialAccountPlatforms.LinkedInMember)
            return PlatformInboxResyncResult.Fail(SocialFailureCodes.NotSupported, MemberRefusalMessage);

        var usable = await tokens.GetAsync(account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
        {
            var authRefused = usable.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformInboxResyncResult.Fail(usable.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, usable.Error!, authRefused);
        }

        var published = await posts.ListAsync(account.WorkspaceId, PostStatuses.Published, 20, ct).ConfigureAwait(false);
        if (!published.IsSuccess)
            return PlatformInboxResyncResult.Fail(published.ErrorCode ?? SocialFailureCodes.StoreUnavailable, published.Error!);

        var orgPosts = published.Value!
            .Where(p => p.AccountId == account.Id && !string.IsNullOrWhiteSpace(p.PlatformPostId))
            .Take(10)
            .ToList();

        var orgUrn = NormalizeOrgUrn(account.PlatformAccountId);
        var collected = new List<UpsertInboxMessageCommand>();

        foreach (var post in orgPosts)
        {
            var postUrn = post.PlatformPostId!.Trim();
            var resp = await linkedIn.GetAsync(
                $"socialActions/{Uri.EscapeDataString(postUrn)}/comments?count=25",
                usable.Value!.AccessToken,
                ct).ConfigureAwait(false);
            if (!resp.IsSuccess)
            {
                var authRefused = resp.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
                return PlatformInboxResyncResult.Fail(resp.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, resp.Error!, authRefused);
            }

            if (resp.Value.ValueKind == JsonValueKind.Object
                && resp.Value.TryGetProperty("elements", out var elements)
                && elements.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in elements.EnumerateArray())
                {
                    var commentUrn = Str(el, "commentUrn") ?? Str(el, "$URN") ?? Str(el, "id");
                    if (string.IsNullOrWhiteSpace(commentUrn)) continue;
                    var actor = Str(el, "actor");
                    var body = el.TryGetProperty("message", out var msgObj) && msgObj.ValueKind == JsonValueKind.Object
                        ? Str(msgObj, "text")
                        : null;
                    var createdMs = el.TryGetProperty("created", out var crObj)
                        && crObj.ValueKind == JsonValueKind.Object
                        && crObj.TryGetProperty("time", out var timeEl)
                        && timeEl.TryGetInt64(out var ms)
                            ? ms
                            : (long?)null;
                    var createdAt = createdMs.HasValue
                        ? DateTimeOffset.FromUnixTimeMilliseconds(createdMs.Value)
                        : DateTimeOffset.UtcNow;
                    var isOwn = string.Equals(actor, orgUrn, StringComparison.Ordinal);

                    collected.Add(new UpsertInboxMessageCommand(
                        account.Id,
                        InboxPlatforms.LinkedInOrganization,
                        ExternalThreadId: commentUrn,
                        ExternalMessageId: commentUrn,
                        Direction: isOwn ? InboxMessageDirections.Outbound : InboxMessageDirections.Inbound,
                        ExternalPostId: postUrn,
                        AuthorExternalId: actor,
                        AuthorDisplayName: null,
                        AuthorHeadline: null,
                        BodyText: body,
                        CreatedAtPlatform: createdAt));
                }
            }
        }

        return PlatformInboxResyncResult.Ok(collected);
    }

    public async Task<PlatformInboxReplyResult> SendReplyAsync(InboxThread thread, string replyText, CancellationToken ct)
    {
        if (thread.Platform == SocialAccountPlatforms.LinkedInMember)
            return PlatformInboxReplyResult.Fail(SocialFailureCodes.NotSupported, MemberRefusalMessage);

        var usable = await tokens.GetAsync(thread.AccountId, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
        {
            var authRefused = usable.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformInboxReplyResult.Fail(usable.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, usable.Error!, authRefused);
        }

        var orgUrn = NormalizeOrgUrn(usable.Value!.Account.PlatformAccountId);
        var targetUrn = thread.ExternalThreadId.Trim();
        var payload = JsonSerializer.Serialize(new
        {
            actor = orgUrn,
            @object = thread.ExternalPostId ?? targetUrn,
            parentComment = targetUrn,
            message = new { text = replyText },
        });

        var created = await linkedIn.CreateAsync(
            $"socialActions/{Uri.EscapeDataString(targetUrn)}/comments",
            payload,
            usable.Value.AccessToken,
            ct).ConfigureAwait(false);

        if (!created.IsSuccess)
        {
            var authRefused = created.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformInboxReplyResult.Fail(created.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, created.Error!, authRefused);
        }

        return PlatformInboxReplyResult.Ok(created.Value!);
    }

    private static string NormalizeOrgUrn(string id)
    {
        var trimmed = id.Trim();
        return trimmed.StartsWith("urn:li:organization:", StringComparison.Ordinal)
            ? trimmed
            : $"urn:li:organization:{trimmed}";
    }

    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}

/// <summary>
/// YouTube Data API v3 inbox client (logger-stripped <see cref="YouTubeClient"/>).
/// Reserves 1 unit for <c>commentThreads.list</c> and 50 units for <c>comments.insert</c>
/// against <see cref="YouTubeQuotaGuard"/>; fails closed with <c>PLATFORM_DAILY_QUOTA_REACHED</c>.
/// </summary>
public sealed class YouTubeInboxClient(
    AccountTokenProvider tokens,
    YouTubeClient youTube,
    YouTubeQuotaGuard quotaGuard) : IPlatformInboxClient
{
    public const int ResyncUnitCost = 1;
    public const int ReplyUnitCost = 50;

    public bool Supports(string accountPlatform) =>
        string.Equals(accountPlatform, SocialAccountPlatforms.YouTube, StringComparison.Ordinal);

    public async Task<PlatformInboxResyncResult> ResyncAsync(PublishingSocialAccount account, CancellationToken ct)
    {
        var reserved = await quotaGuard.ReserveUnitsAsync(account.WorkspaceId, ResyncUnitCost, "commentThreads.list", ct).ConfigureAwait(false);
        if (!reserved.IsSuccess)
            return PlatformInboxResyncResult.Fail(reserved.ErrorCode ?? PublishingFailureCodes.PlatformDailyQuotaReached, reserved.Error!);

        var usable = await tokens.GetAsync(account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
        {
            var authRefused = usable.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformInboxResyncResult.Fail(usable.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, usable.Error!, authRefused);
        }

        var response = await youTube.GetAsync(
            $"commentThreads?part=snippet,replies&allThreadsRelatedToChannelId={Uri.EscapeDataString(account.PlatformAccountId.Trim())}&maxResults=50",
            usable.Value!.AccessToken,
            ct).ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            var authRefused = response.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformInboxResyncResult.Fail(response.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, response.Error!, authRefused);
        }

        var collected = new List<UpsertInboxMessageCommand>();
        if (response.Value.ValueKind == JsonValueKind.Object
            && response.Value.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var threadId = Str(item, "id");
                if (string.IsNullOrWhiteSpace(threadId)) continue;
                if (!item.TryGetProperty("snippet", out var threadSnippet) || threadSnippet.ValueKind != JsonValueKind.Object)
                    continue;
                var videoId = Str(threadSnippet, "videoId");

                if (threadSnippet.TryGetProperty("topLevelComment", out var topComment) && topComment.ValueKind == JsonValueKind.Object)
                {
                    AddYouTubeComment(collected, account, threadId, videoId, topComment);
                }

                if (item.TryGetProperty("replies", out var repliesObj)
                    && repliesObj.ValueKind == JsonValueKind.Object
                    && repliesObj.TryGetProperty("comments", out var replyItems)
                    && replyItems.ValueKind == JsonValueKind.Array)
                {
                    foreach (var reply in replyItems.EnumerateArray())
                        AddYouTubeComment(collected, account, threadId, videoId, reply);
                }
            }
        }

        return PlatformInboxResyncResult.Ok(collected);
    }

    public async Task<PlatformInboxReplyResult> SendReplyAsync(InboxThread thread, string replyText, CancellationToken ct)
    {
        var reserved = await quotaGuard.ReserveUnitsAsync(thread.WorkspaceId, ReplyUnitCost, "comments.insert", ct).ConfigureAwait(false);
        if (!reserved.IsSuccess)
            return PlatformInboxReplyResult.Fail(reserved.ErrorCode ?? PublishingFailureCodes.PlatformDailyQuotaReached, reserved.Error!);

        var usable = await tokens.GetAsync(thread.AccountId, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
        {
            var authRefused = usable.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformInboxReplyResult.Fail(usable.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, usable.Error!, authRefused);
        }

        var payload = JsonSerializer.Serialize(new
        {
            snippet = new
            {
                parentId = thread.ExternalThreadId.Trim(),
                textOriginal = replyText,
            },
        });

        var created = await youTube.PostJsonAsync("comments?part=snippet", payload, usable.Value!.AccessToken, ct).ConfigureAwait(false);
        if (!created.IsSuccess)
        {
            var authRefused = created.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;
            return PlatformInboxReplyResult.Fail(created.ErrorCode ?? SocialFailureCodes.PlatformUnavailable, created.Error!, authRefused);
        }

        var id = Str(created.Value, "id");
        if (string.IsNullOrWhiteSpace(id))
            return PlatformInboxReplyResult.Fail(SocialFailureCodes.OutcomeUnknown, "YouTube accepted the comment reply but returned no id.");

        return PlatformInboxReplyResult.Ok(id);
    }

    private static void AddYouTubeComment(
        List<UpsertInboxMessageCommand> target,
        PublishingSocialAccount account,
        string externalThreadId,
        string? videoId,
        JsonElement comment)
    {
        var commentId = Str(comment, "id");
        if (string.IsNullOrWhiteSpace(commentId)) return;
        if (!comment.TryGetProperty("snippet", out var snippet) || snippet.ValueKind != JsonValueKind.Object) return;

        var authorChannelId = snippet.TryGetProperty("authorChannelId", out var ac) && ac.ValueKind == JsonValueKind.Object
            ? Str(ac, "value")
            : null;
        var authorName = Str(snippet, "authorDisplayName");
        var text = Str(snippet, "textOriginal") ?? Str(snippet, "textDisplay");
        var published = Str(snippet, "publishedAt");
        var createdAt = DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUniversalTime()
            : DateTimeOffset.UtcNow;
        var isOwn = string.Equals(authorChannelId, account.PlatformAccountId, StringComparison.Ordinal);

        target.Add(new UpsertInboxMessageCommand(
            account.Id,
            InboxPlatforms.YouTube,
            ExternalThreadId: externalThreadId,
            ExternalMessageId: commentId,
            Direction: isOwn ? InboxMessageDirections.Outbound : InboxMessageDirections.Inbound,
            ExternalPostId: videoId,
            AuthorExternalId: authorChannelId,
            AuthorDisplayName: authorName,
            AuthorHeadline: null,
            BodyText: text,
            CreatedAtPlatform: createdAt));
    }

    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
