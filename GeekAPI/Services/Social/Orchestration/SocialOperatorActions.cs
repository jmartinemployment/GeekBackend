using GeekAPI.Services.Social.Listener;
using GeekAPI.Services.Social.Realtime;
using GeekAPI.Services.Social.Scheduling;
using GeekAPI.Services.Social.Sending;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Orchestration;

/// <summary>A change the Reviewer checked first: either it was made, or the Reviewer refused the text and nothing changed.</summary>
public sealed class SocialReviewed<T>
{
    public T? Value { get; init; }

    /// <summary>The <see cref="ReviewRules"/> the text broke, or null when it passed and the change was made.</summary>
    public IReadOnlyList<string>? Violations { get; init; }

    public static SocialReviewed<T> Made(T value) => new() { Value = value };

    public static SocialReviewed<T> Refused(IReadOnlyList<string> violations) => new() { Violations = violations };
}

/// <summary>An approval and the send that followed it.</summary>
public sealed class SocialApproval
{
    public required ReplyDraft Draft { get; init; }
    public required SocialSendOutcome Send { get; init; }
}

/// <summary>
/// What an operator does from the screen: edit, approve, reject, publish, like and resync. Every route
/// in api/social/* reaches the agents and the store through here, never directly. Text a person wrote
/// or approved passes the Reviewer before it is stored or sent; a send goes through the send step and
/// the Sender, once. Nothing here calls a platform or a language model itself.
/// </summary>
public sealed class SocialOperatorActions
{
    private readonly ISocialStore _store;
    private readonly IOutboundTextReviewer _reviewer;
    private readonly ISocialSendStep _sendStep;
    private readonly ISocialTokenProvider _tokens;
    private readonly SocialSender _sender;
    private readonly SocialResync _resync;
    private readonly IPostWriter _postWriter;
    private readonly ISocialRealtime _realtime;
    private readonly IHeldPostScheduler _scheduler;
    private readonly TimeProvider _clock;
    private readonly ILogger<SocialOperatorActions> _logger;

    public SocialOperatorActions(
        ISocialStore store,
        IOutboundTextReviewer reviewer,
        ISocialSendStep sendStep,
        ISocialTokenProvider tokens,
        SocialSender sender,
        SocialResync resync,
        IPostWriter postWriter,
        ISocialRealtime realtime,
        IHeldPostScheduler scheduler,
        TimeProvider clock,
        ILogger<SocialOperatorActions> logger)
    {
        _store = store;
        _reviewer = reviewer;
        _sendStep = sendStep;
        _tokens = tokens;
        _sender = sender;
        _resync = resync;
        _postWriter = postWriter;
        _realtime = realtime;
        _scheduler = scheduler;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>A person's edit of a pending draft. The Reviewer checks the new text first; a refusal changes nothing.</summary>
    public async Task<Result<SocialReviewed<ReplyDraft>>> EditAsync(Guid tenantId, Guid draftId, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Result<SocialReviewed<ReplyDraft>>.Failure("The reply needs text.", SocialFailureCodes.InvalidRequest);

        var draft = await _store.GetDraftAsync(tenantId, draftId, ct).ConfigureAwait(false);
        if (!draft.IsSuccess)
            return Pass<SocialReviewed<ReplyDraft>>(draft.Error, draft.ErrorCode, "load the draft");
        if (draft.Value!.Status != ReplyDraftStatuses.Pending)
            return Result<SocialReviewed<ReplyDraft>>.Failure($"The draft is {draft.Value.Status}; only a pending draft is edited.", SocialFailureCodes.Conflict);

        var violations = await ReviewReplyAsync(draft.Value, text, ct).ConfigureAwait(false);
        if (!violations.IsSuccess)
            return Result<SocialReviewed<ReplyDraft>>.Failure(violations.Error!, violations.ErrorCode!);
        if (violations.Value is { } broken)
            return Result<SocialReviewed<ReplyDraft>>.Success(SocialReviewed<ReplyDraft>.Refused(broken));

        var edited = await _store.EditDraftAsync(tenantId, draftId, new EditReplyDraftCommand { DraftText = text.Trim() }, ct).ConfigureAwait(false);
        if (!edited.IsSuccess)
            return Pass<SocialReviewed<ReplyDraft>>(edited.Error, edited.ErrorCode, "edit the draft");

        await _realtime.DraftChangedAsync(tenantId, draftId, edited.Value!.AccountId, edited.Value.Status, ct).ConfigureAwait(false);
        return Result<SocialReviewed<ReplyDraft>>.Success(SocialReviewed<ReplyDraft>.Made(edited.Value));
    }

    /// <summary>
    /// Approves a pending draft whose text passes the Reviewer, then sends it at once. A draft a person
    /// must write is approved only after its text is written. A refusal approves nothing.
    /// </summary>
    public async Task<Result<SocialReviewed<SocialApproval>>> ApproveAsync(Guid tenantId, Guid draftId, string actorUserId, CancellationToken ct)
    {
        var draft = await _store.GetDraftAsync(tenantId, draftId, ct).ConfigureAwait(false);
        if (!draft.IsSuccess)
            return Pass<SocialReviewed<SocialApproval>>(draft.Error, draft.ErrorCode, "load the draft");
        if (draft.Value!.Status != ReplyDraftStatuses.Pending)
            return Result<SocialReviewed<SocialApproval>>.Failure($"The draft is {draft.Value.Status}; only a pending draft is approved.", SocialFailureCodes.Conflict);
        if (string.IsNullOrWhiteSpace(draft.Value.DraftText))
            return Result<SocialReviewed<SocialApproval>>.Failure("Write the reply and save it before approving.", SocialFailureCodes.InvalidRequest);

        var violations = await ReviewReplyAsync(draft.Value, draft.Value.DraftText, ct).ConfigureAwait(false);
        if (!violations.IsSuccess)
            return Result<SocialReviewed<SocialApproval>>.Failure(violations.Error!, violations.ErrorCode!);
        if (violations.Value is { } broken)
            return Result<SocialReviewed<SocialApproval>>.Success(SocialReviewed<SocialApproval>.Refused(broken));

        var approved = await _store.TransitionDraftAsync(tenantId, draftId, new TransitionReplyDraftCommand
        {
            From = ReplyDraftStatuses.Pending,
            To = ReplyDraftStatuses.Approved,
            At = Now(),
        }, ct).ConfigureAwait(false);
        if (!approved.IsSuccess)
            return Pass<SocialReviewed<SocialApproval>>(approved.Error, approved.ErrorCode, "approve the draft");

        _logger.LogInformation("Draft {DraftId} was approved by {UserId}.", draftId, actorUserId);
        await _realtime.DraftChangedAsync(tenantId, draftId, approved.Value!.AccountId, ReplyDraftStatuses.Approved, ct).ConfigureAwait(false);

        var sent = await _sendStep.SendAsync(tenantId, draftId, actorUserId, ct).ConfigureAwait(false);
        var outcome = sent.IsSuccess
            ? sent.Value!
            : new SocialSendOutcome { Code = sent.ErrorCode, Error = $"Approved, and the send could not start: {sent.Error}", Draft = approved.Value };
        return Result<SocialReviewed<SocialApproval>>.Success(SocialReviewed<SocialApproval>.Made(new SocialApproval
        {
            Draft = outcome.Draft ?? approved.Value,
            Send = outcome,
        }));
    }

    /// <summary>Sends an approved draft a limit or a pause held back.</summary>
    public Task<Result<SocialSendOutcome>> SendAsync(Guid tenantId, Guid draftId, string actorUserId, CancellationToken ct) =>
        _sendStep.SendAsync(tenantId, draftId, actorUserId, ct);

    /// <summary>Rejects a pending or approved draft. Nothing is sent and it cannot be sent later.</summary>
    public async Task<Result<ReplyDraft>> RejectAsync(Guid tenantId, Guid draftId, string actorUserId, CancellationToken ct)
    {
        var draft = await _store.GetDraftAsync(tenantId, draftId, ct).ConfigureAwait(false);
        if (!draft.IsSuccess)
            return Pass<ReplyDraft>(draft.Error, draft.ErrorCode, "load the draft");
        if (draft.Value!.Status is not (ReplyDraftStatuses.Pending or ReplyDraftStatuses.Approved))
            return Result<ReplyDraft>.Failure($"The draft is {draft.Value.Status} and can no longer be rejected.", SocialFailureCodes.Conflict);

        var rejected = await _store.TransitionDraftAsync(tenantId, draftId, new TransitionReplyDraftCommand
        {
            From = draft.Value.Status,
            To = ReplyDraftStatuses.Rejected,
            At = Now(),
        }, ct).ConfigureAwait(false);
        if (!rejected.IsSuccess)
            return Pass<ReplyDraft>(rejected.Error, rejected.ErrorCode, "reject the draft");

        _logger.LogInformation("Draft {DraftId} was rejected by {UserId}.", draftId, actorUserId);
        await _realtime.DraftChangedAsync(tenantId, draftId, rejected.Value!.AccountId, ReplyDraftStatuses.Rejected, ct).ConfigureAwait(false);
        return rejected;
    }

    /// <summary>
    /// The Post Writer's suggestion for an article. Nothing is stored or posted. The article reaches the AI provider
    /// only once the tenant has accepted the AI terms, as a comment does; until then it is refused and nothing is sent.
    /// </summary>
    public async Task<Result<PostCopySuggestion>> SuggestPostCopyAsync(Guid tenantId, PostCopyRequest request, CancellationToken ct)
    {
        var tenant = await _store.GetTenantAsync(tenantId, ct).ConfigureAwait(false);
        if (!tenant.IsSuccess)
            return Pass<PostCopySuggestion>(tenant.Error, tenant.ErrorCode, "load the tenant");
        if (tenant.Value!.AiConsentAcceptedAt is null)
        {
            return Result<PostCopySuggestion>.Failure(
                "Accept the AI terms before GeekSocial sends an article to the AI provider.", SocialFailureCodes.Forbidden);
        }

        request.TenantId = tenantId;
        return await _postWriter.WriteAsync(tenant.Value.Name, request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Publishes a post a person wrote or edited. The Reviewer checks its text (the post's own link is the
    /// only one it may carry); the Sender publishes it once; then it is stored. A post that went live and
    /// could not be stored is reported as such, with the platform's id, and is never published again.
    /// </summary>
    public async Task<Result<SocialReviewed<SocialPost>>> PublishAsync(Guid tenantId, Guid accountId, SocialPostRequest post, string actorUserId, CancellationToken ct)
    {
        var account = await _store.GetAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!account.IsSuccess)
            return Pass<SocialReviewed<SocialPost>>(account.Error, account.ErrorCode, "load the account");
        if (account.Value!.Status != SocialAccountStatuses.Connected)
            return Result<SocialReviewed<SocialPost>>.Failure("The account must be reconnected before it can post.", SocialFailureCodes.TokenInvalid);
        if (account.Value.SendsDisabled)
            return Result<SocialReviewed<SocialPost>>.Failure("Sends are paused for this account.", SocialFailureCodes.Conflict);
        if (string.IsNullOrWhiteSpace(post.Text))
            return Result<SocialReviewed<SocialPost>>.Failure("A post needs text.", SocialFailureCodes.InvalidRequest);

        var review = _reviewer.Review(new OutboundText
        {
            Kind = OutboundTextKinds.Post,
            Platform = account.Value.Platform,
            Text = post.Text,
            ApprovedLinks = post.LinksItMayCarry(),
        });
        if (!review.IsSuccess)
            return Result<SocialReviewed<SocialPost>>.Failure(review.Error!, review.ErrorCode ?? SocialFailureCodes.InvalidRequest);
        if (!review.Value!.Passed)
            return Result<SocialReviewed<SocialPost>>.Success(SocialReviewed<SocialPost>.Refused(review.Value.Violations));

        var token = await _tokens.GetTokenAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!token.IsSuccess)
            return Pass<SocialReviewed<SocialPost>>(token.Error, token.ErrorCode, "get the token");

        var published = await _sender.PublishAsync(account.Value, token.Value!, post, actorUserId, ct).ConfigureAwait(false);
        if (!published.IsSuccess)
            return Result<SocialReviewed<SocialPost>>.Failure(published.Error!, published.ErrorCode!);

        var now = Now();
        var stored = await _store.RecordPostAsync(tenantId, new RecordSocialPostCommand
        {
            AccountId = accountId,
            PlatformPostId = published.Value!.PlatformPostId,
            Kind = post.Kind,
            Text = post.Text,
            LinkUrl = post.LinkUrl,
            ImageUrl = post.ImageUrl,
            ScheduledFor = post.ScheduledFor,
            PublishedAt = published.Value.Scheduled ? null : now,
        }, ct).ConfigureAwait(false);
        if (!stored.IsSuccess)
        {
            _logger.LogCritical("Post {PlatformPostId} is live on account {AccountId} and could not be stored: {Code}.",
                published.Value.PlatformPostId, accountId, stored.ErrorCode);
            // outcome_unknown, not the store's own code: the post is on the network and must never be sent again, which is
            // what that code tells the screen and the scheduler. A store_unavailable here read as "nothing happened, try again".
            return Result<SocialReviewed<SocialPost>>.Failure(
                $"The post is live (id {published.Value.PlatformPostId}) and could not be recorded: {stored.Error} Do not publish it again.",
                SocialFailureCodes.OutcomeUnknown);
        }

        _logger.LogInformation("Account {AccountId} published post {PlatformPostId}.", accountId, published.Value.PlatformPostId);
        return Result<SocialReviewed<SocialPost>>.Success(SocialReviewed<SocialPost>.Made(stored.Value!));
    }

    /// <summary>
    /// Opens an upload for a finished video a person is about to send, with the privacy and the time they chose. The Reviewer
    /// checks its title and description first; a refusal opens nothing. The file goes from the person's browser to the address
    /// this answers with.
    /// </summary>
    public async Task<Result<SocialReviewed<SocialVideoUploadStart>>> StartVideoUploadAsync(
        Guid tenantId, Guid accountId, SocialVideoUploadRequest video, string actorUserId, CancellationToken ct)
    {
        var account = await _store.GetAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!account.IsSuccess)
            return Pass<SocialReviewed<SocialVideoUploadStart>>(account.Error, account.ErrorCode, "load the account");
        if (account.Value!.Status != SocialAccountStatuses.Connected)
            return Result<SocialReviewed<SocialVideoUploadStart>>.Failure("The account must be reconnected before it can post.", SocialFailureCodes.TokenInvalid);
        if (account.Value.SendsDisabled)
            return Result<SocialReviewed<SocialVideoUploadStart>>.Failure("Sends are paused for this account.", SocialFailureCodes.Conflict);

        var valid = SocialVideoUploadValidator.Validate(video);
        if (!valid.IsSuccess)
            return Result<SocialReviewed<SocialVideoUploadStart>>.Failure(valid.Error!, valid.ErrorCode!);
        if (valid.Value!.PublishAt is { } at)
        {
            var lead = at - Now();
            if (lead < HeldPostScheduler.MinLead || lead > HeldPostScheduler.MaxLead)
            {
                return Result<SocialReviewed<SocialVideoUploadStart>>.Failure(
                    $"A video can be scheduled from {HeldPostScheduler.MinLead.TotalMinutes:0} minute to {HeldPostScheduler.MaxLead.TotalDays:0} days ahead.",
                    SocialFailureCodes.InvalidRequest);
            }
        }

        var review = _reviewer.Review(new OutboundText
        {
            Kind = OutboundTextKinds.Post,
            Platform = account.Value.Platform,
            Text = valid.Value!.Description.Length == 0 ? valid.Value.Title : $"{valid.Value.Title}\n{valid.Value.Description}",
            ApprovedLinks = valid.Value.ApprovedLink is { } link ? new List<string> { link } : new List<string>(),
        });
        if (!review.IsSuccess)
            return Result<SocialReviewed<SocialVideoUploadStart>>.Failure(review.Error!, review.ErrorCode ?? SocialFailureCodes.InvalidRequest);
        if (!review.Value!.Passed)
            return Result<SocialReviewed<SocialVideoUploadStart>>.Success(SocialReviewed<SocialVideoUploadStart>.Refused(review.Value.Violations));

        var token = await _tokens.GetTokenAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!token.IsSuccess)
            return Pass<SocialReviewed<SocialVideoUploadStart>>(token.Error, token.ErrorCode, "get the token");

        var started = await _sender.StartVideoUploadAsync(account.Value, token.Value!, valid.Value, ct).ConfigureAwait(false);
        if (!started.IsSuccess)
            return Result<SocialReviewed<SocialVideoUploadStart>>.Failure(started.Error!, started.ErrorCode!);

        _logger.LogInformation("Account {AccountId}: a {Privacy} video upload was opened by {UserId}.", accountId, valid.Value.Privacy, actorUserId);
        return Result<SocialReviewed<SocialVideoUploadStart>>.Success(SocialReviewed<SocialVideoUploadStart>.Made(started.Value!));
    }

    /// <summary>
    /// Records a video the person's browser sent, once YouTube says it has it on exactly this channel. What is recorded is
    /// YouTube's own answer and never the browser's. Asked twice for one video, it answers the post already kept.
    /// </summary>
    public async Task<Result<SocialPost>> FinishVideoAsync(Guid tenantId, Guid accountId, string videoId, string actorUserId, CancellationToken ct)
    {
        var account = await _store.GetAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!account.IsSuccess)
            return Pass<SocialPost>(account.Error, account.ErrorCode, "load the account");

        var kept = await KeptAsync(tenantId, accountId, videoId, ct).ConfigureAwait(false);
        if (!kept.IsSuccess)
            return Pass<SocialPost>(kept.Error, kept.ErrorCode, "read the posts");
        if (kept.Value is { } already)
            return Result<SocialPost>.Success(already);

        var token = await _tokens.GetTokenAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!token.IsSuccess)
            return Pass<SocialPost>(token.Error, token.ErrorCode, "get the token");

        var found = await _sender.FindVideoAsync(account.Value!, token.Value!, videoId, actorUserId, ct).ConfigureAwait(false);
        if (!found.IsSuccess)
            return Result<SocialPost>.Failure(found.Error!, found.ErrorCode!);

        var video = found.Value!;
        var stored = await _store.RecordPostAsync(tenantId, new RecordSocialPostCommand
        {
            AccountId = accountId,
            PlatformPostId = video.VideoId,
            Kind = SocialPostKinds.Video,
            Text = video.Description.Length == 0 ? video.Title : $"{video.Title}\n\n{video.Description}",
            LinkUrl = $"https://www.youtube.com/watch?v={video.VideoId}",
            ScheduledFor = video.PublishAt,
            // A private or an unlisted video is on YouTube and published to no one, so it carries no time of publishing.
            PublishedAt = video.Privacy == SocialVideoPrivacies.Public ? Now() : null,
        }, ct).ConfigureAwait(false);
        if (stored.IsSuccess)
        {
            _logger.LogInformation("Account {AccountId}: video {PlatformPostId} is on YouTube.", accountId, video.VideoId);
            return Result<SocialPost>.Success(stored.Value!);
        }

        _logger.LogCritical("Video {PlatformPostId} is on account {AccountId} and could not be stored: {Code}.", video.VideoId, accountId, stored.ErrorCode);
        return Result<SocialPost>.Failure(
            $"The video is on YouTube (id {video.VideoId}) and could not be recorded: {stored.Error} Do not send it again.",
            SocialFailureCodes.OutcomeUnknown);
    }

    private async Task<Result<SocialPost?>> KeptAsync(Guid tenantId, Guid accountId, string videoId, CancellationToken ct)
    {
        var posts = await _store.ListPostsAsync(tenantId, accountId, 0, ct).ConfigureAwait(false);
        return posts.IsSuccess
            ? Result<SocialPost?>.Success(posts.Value!.FirstOrDefault(post => post.PlatformPostId == videoId))
            : Result<SocialPost?>.Failure(posts.Error!, posts.ErrorCode!);
    }

    /// <summary>Opens a thumbnail's upload for a video on this channel. The picture goes from the person's browser to Google.</summary>
    public async Task<Result<SocialVideoUploadStart>> StartThumbnailAsync(
        Guid tenantId, Guid accountId, SocialThumbnailRequest request, CancellationToken ct)
    {
        var account = await _store.GetAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!account.IsSuccess)
            return Pass<SocialVideoUploadStart>(account.Error, account.ErrorCode, "load the account");
        if (account.Value!.Status != SocialAccountStatuses.Connected)
            return Result<SocialVideoUploadStart>.Failure("The account must be reconnected before it can post.", SocialFailureCodes.TokenInvalid);
        if (account.Value.SendsDisabled)
            return Result<SocialVideoUploadStart>.Failure("Sends are paused for this account.", SocialFailureCodes.Conflict);

        var token = await _tokens.GetTokenAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!token.IsSuccess)
            return Pass<SocialVideoUploadStart>(token.Error, token.ErrorCode, "get the token");

        return await _sender.StartThumbnailAsync(account.Value, token.Value!, request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Holds a post for a chosen time. GeekSocial keeps it and sends it then, the same way for every network: the network is
    /// asked to publish at that moment, never to schedule. The same checks as a post sent now run first (the account is
    /// connected and not paused, the post is the shape the network takes, the Reviewer passes the text), and they run again
    /// when the time comes. A time outside the window, or one that is not UTC, is refused and nothing is held.
    /// </summary>
    public async Task<Result<SocialReviewed<HeldPost>>> ScheduleAsync(Guid tenantId, Guid accountId, SocialPostRequest post, string actorUserId, CancellationToken ct)
    {
        if (post.ScheduledFor is not { } at)
            return Result<SocialReviewed<HeldPost>>.Failure("A scheduled time is required.", SocialFailureCodes.InvalidRequest);
        if (at.Kind != DateTimeKind.Utc)
            return Result<SocialReviewed<HeldPost>>.Failure("A scheduled time must be in UTC.", SocialFailureCodes.InvalidRequest);

        var now = Now();
        var lead = at - now;
        if (lead < HeldPostScheduler.MinLead || lead > HeldPostScheduler.MaxLead)
        {
            return Result<SocialReviewed<HeldPost>>.Failure(
                $"A post can be scheduled from {HeldPostScheduler.MinLead.TotalMinutes:0} minute to {HeldPostScheduler.MaxLead.TotalDays:0} days ahead.",
                SocialFailureCodes.InvalidRequest);
        }

        var account = await _store.GetAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!account.IsSuccess)
            return Pass<SocialReviewed<HeldPost>>(account.Error, account.ErrorCode, "load the account");
        if (account.Value!.Status != SocialAccountStatuses.Connected)
            return Result<SocialReviewed<HeldPost>>.Failure("The account must be reconnected before it can post.", SocialFailureCodes.TokenInvalid);
        if (account.Value.SendsDisabled)
            return Result<SocialReviewed<HeldPost>>.Failure("Sends are paused for this account.", SocialFailureCodes.Conflict);
        if (string.IsNullOrWhiteSpace(post.Text))
            return Result<SocialReviewed<HeldPost>>.Failure("A post needs text.", SocialFailureCodes.InvalidRequest);

        // The shape the network takes, checked as if it were sent now: the schedule is GeekSocial's, not the network's.
        var shape = new SocialPostRequest
        {
            Kind = post.Kind, Text = post.Text, LinkUrl = post.LinkUrl, LinkTitle = post.LinkTitle,
            LinkDescription = post.LinkDescription, ImageUrl = post.ImageUrl, VideoUrl = post.VideoUrl, ScheduledFor = null,
        };
        var valid = SocialPostRequestValidator.Validate(account.Value.Platform, shape, now);
        if (!valid.IsSuccess)
            return Result<SocialReviewed<HeldPost>>.Failure(valid.Error!, valid.ErrorCode ?? SocialFailureCodes.InvalidRequest);

        var review = _reviewer.Review(new OutboundText
        {
            Kind = OutboundTextKinds.Post,
            Platform = account.Value.Platform,
            Text = post.Text,
            ApprovedLinks = post.LinksItMayCarry(),
        });
        if (!review.IsSuccess)
            return Result<SocialReviewed<HeldPost>>.Failure(review.Error!, review.ErrorCode ?? SocialFailureCodes.InvalidRequest);
        if (!review.Value!.Passed)
            return Result<SocialReviewed<HeldPost>>.Success(SocialReviewed<HeldPost>.Refused(review.Value.Violations));

        var held = await _store.HoldPostAsync(tenantId, new HoldPostCommand
        {
            ActorUserId = actorUserId,
            Text = post.Text,
            ImageUrl = post.ImageUrl,
            VideoUrl = post.VideoUrl,
            LinkUrl = post.LinkUrl,
            LinkTitle = post.LinkTitle,
            LinkDescription = post.LinkDescription,
            ApprovedLink = post.ApprovedLink,
            PublishAt = at,
            At = now,
            Targets = new List<HoldPostTargetCommand> { new() { AccountId = accountId, Kind = post.Kind } },
        }, ct).ConfigureAwait(false);
        if (!held.IsSuccess)
            return Pass<SocialReviewed<HeldPost>>(held.Error, held.ErrorCode, "hold the post");

        // Stored first: if the timer cannot be armed now, the post is queued in the store and is armed at the next start.
        await _scheduler.RegisterAsync(held.Value!.Id, held.Value.PublishAt, ct).ConfigureAwait(false);

        _logger.LogInformation("Account {AccountId} will publish held post {HeldPostId} at {PublishAt:o}.", accountId, held.Value.Id, held.Value.PublishAt);
        await _realtime.HeldPostChangedAsync(tenantId, held.Value.Id, SocialHeldPostStatuses.Queued, ct).ConfigureAwait(false);
        return Result<SocialReviewed<HeldPost>>.Success(SocialReviewed<HeldPost>.Made(held.Value));
    }

    /// <summary>
    /// Cancels a held post that has not started. The store decides first, in one conditional statement: a post whose timer has
    /// already claimed it answers conflict and is left to finish, so it is never reported as cancelled when it was not. Only after
    /// the store cancels is the timer stopped.
    /// </summary>
    public async Task<Result<HeldPost>> CancelHeldPostAsync(Guid tenantId, Guid heldPostId, CancellationToken ct)
    {
        var cancelled = await _store.CancelHeldPostAsync(tenantId, heldPostId, new HeldPostAtCommand { At = Now() }, ct).ConfigureAwait(false);
        if (!cancelled.IsSuccess)
            return cancelled.ErrorCode == SocialFailureCodes.Conflict
                ? cancelled
                : Pass<HeldPost>(cancelled.Error, cancelled.ErrorCode, "cancel the held post");

        _scheduler.Disarm(heldPostId);
        _logger.LogInformation("Held post {HeldPostId} was cancelled.", heldPostId);
        await _realtime.HeldPostChangedAsync(tenantId, heldPostId, SocialHeldPostStatuses.Cancelled, ct).ConfigureAwait(false);
        return cancelled;
    }

    /// <summary>Likes the comment an event is about, as the account. One attempt, audited by the Sender.</summary>
    public async Task<Result<SocialReactionResult>> ReactAsync(Guid tenantId, Guid eventId, string reactionType, string actorUserId, CancellationToken ct)
    {
        var ev = await _store.GetEventAsync(tenantId, eventId, ct).ConfigureAwait(false);
        if (!ev.IsSuccess)
            return Pass<SocialReactionResult>(ev.Error, ev.ErrorCode, "load the comment");
        if (string.IsNullOrWhiteSpace(ev.Value!.PlatformCommentId))
            return Result<SocialReactionResult>.Failure("This event names no comment to react to.", SocialFailureCodes.InvalidRequest);

        var account = await _store.GetAccountAsync(tenantId, ev.Value.AccountId, ct).ConfigureAwait(false);
        if (!account.IsSuccess)
            return Pass<SocialReactionResult>(account.Error, account.ErrorCode, "load the account");
        if (account.Value!.Status != SocialAccountStatuses.Connected)
            return Result<SocialReactionResult>.Failure("The account must be reconnected before it can react.", SocialFailureCodes.TokenInvalid);
        if (account.Value.SendsDisabled)
            return Result<SocialReactionResult>.Failure("Sends are paused for this account.", SocialFailureCodes.Conflict);

        var token = await _tokens.GetTokenAsync(tenantId, account.Value.Id, ct).ConfigureAwait(false);
        if (!token.IsSuccess)
            return Pass<SocialReactionResult>(token.Error, token.ErrorCode, "get the token");

        return await _sender.ReactAsync(account.Value, token.Value!, new SocialReactionRequest
        {
            TargetKind = SocialTargetKinds.Comment,
            PlatformTargetId = ev.Value.PlatformCommentId,
            ReactionType = reactionType,
        }, actorUserId, ct).ConfigureAwait(false);
    }

    /// <summary>Reads the comments the webhooks may have missed under the account's posts and takes in the new ones.</summary>
    public Task<Result<SocialResyncResult>> ResyncAsync(Guid tenantId, Guid accountId, CancellationToken ct) =>
        _resync.ResyncAsync(tenantId, accountId, ct);

    /// <summary>Saves the account's pause switch, its one setting. No setting sends a reply without a person.</summary>
    public async Task<Result<SocialAccount>> UpdateSettingsAsync(Guid tenantId, Guid accountId, UpdateSocialAccountSettingsCommand command, CancellationToken ct)
    {
        var updated = await _store.UpdateSettingsAsync(tenantId, accountId, new UpdateSocialAccountSettingsCommand
        {
            SendsDisabled = command.SendsDisabled,
        }, ct).ConfigureAwait(false);
        if (!updated.IsSuccess)
            return Pass<SocialAccount>(updated.Error, updated.ErrorCode, "save the account settings");

        _logger.LogInformation("Account {AccountId} settings saved: sends paused {Paused}.", accountId, updated.Value!.SendsDisabled);
        await _realtime.AccountChangedAsync(tenantId, accountId, updated.Value.Status, ct).ConfigureAwait(false);
        return updated;
    }

    /// <summary>Null when the reply text passes, the rules it breaks when it does not, or a failed Result when the Reviewer could not run.</summary>
    private async Task<Result<IReadOnlyList<string>?>> ReviewReplyAsync(ReplyDraft draft, string text, CancellationToken ct)
    {
        var ev = await _store.GetEventAsync(draft.TenantId, draft.EngagementEventId, ct).ConfigureAwait(false);
        if (!ev.IsSuccess)
            return Pass<IReadOnlyList<string>?>(ev.Error, ev.ErrorCode, "load the comment");

        var links = await _sendStep.ApprovedLinksAsync(ev.Value!, ct).ConfigureAwait(false);
        if (!links.IsSuccess)
            return Pass<IReadOnlyList<string>?>(links.Error, links.ErrorCode, "load the post");

        var review = _reviewer.Review(new OutboundText
        {
            Kind = OutboundTextKinds.Reply,
            Platform = draft.Platform,
            Text = text,
            ApprovedLinks = links.Value!,
        });
        if (!review.IsSuccess)
            return Result<IReadOnlyList<string>?>.Failure(review.Error!, review.ErrorCode ?? SocialFailureCodes.InvalidRequest);

        return Result<IReadOnlyList<string>?>.Success(review.Value!.Passed ? null : review.Value.Violations);
    }

    /// <summary>Carries a failure on with its code, logged at the step that failed.</summary>
    private Result<T> Pass<T>(string? error, string? code, string step)
    {
        _logger.LogError("GeekSocial could not {Step}: {Code}. {Error}", step, code, error);
        return Result<T>.Failure(error ?? $"Could not {step}.", code ?? SocialFailureCodes.StoreUnavailable);
    }

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;
}
