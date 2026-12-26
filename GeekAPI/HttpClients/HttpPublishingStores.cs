using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// repo/publishing/* over the GeekRepository client: posts, the sender's side of them, connected accounts and connect choices. The
/// sender's calls carry no workspace (it serves every workspace); every other call names its workspace.
/// </summary>
public sealed class HttpPublishingStores(HttpClient http, ILogger<HttpPublishingStores> logger)
    : HttpStoreClient(http, logger), IPostStore, IPostSendingStore, ISocialAccountStore, IConnectChoiceStore,
      IDataProtectionKeyStore, IPublishingStepFailureStore, IPublishingMaintenanceStore,
      IDraftApprovalStore, IClientReviewLinkStore, IYouTubeQuotaStore, IAnalyticsStore, IInboxStore, IInboxTriageStore,
      IListeningIdeasStore, IStrategyReportStore, ISmartQueueStore
{
    // ----- Posts -----

    async Task<Result<IReadOnlyList<Post>>> IPostStore.ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct)
    {
        var query = status is null ? $"?limit={Num(limit)}" : $"?status={Uri.EscapeDataString(status)}&limit={Num(limit)}";
        return AsReadOnly(await SendAsync<List<Post>>(workspaceId, HttpMethod.Get, $"repo/publishing/posts{query}", null, ct).ConfigureAwait(false));
    }

    Task<Result<Post>> IPostStore.GetAsync(Guid workspaceId, Guid postId, CancellationToken ct) =>
        SendAsync<Post>(workspaceId, HttpMethod.Get, $"repo/publishing/posts/{postId}", null, ct);

    Task<Result<Post>> IPostStore.CreateAsync(Guid workspaceId, NewPostCommand command, CancellationToken ct) =>
        SendAsync<Post>(workspaceId, HttpMethod.Post, "repo/publishing/posts", command, ct);

    Task<Result<Post>> IPostStore.DeleteAsync(Guid workspaceId, Guid postId, CancellationToken ct) =>
        SendAsync<Post>(workspaceId, HttpMethod.Delete, $"repo/publishing/posts/{postId}", null, ct);

    Task<Result<Post>> IPostStore.RescheduleAsync(Guid workspaceId, Guid postId, ReschedulePostCommand command, CancellationToken ct) =>
        SendAsync<Post>(workspaceId, HttpMethod.Put, $"repo/publishing/posts/{postId}/schedule", command, ct);

    // ----- The sender -----

    async Task<Result<IReadOnlyList<SenderPost>>> IPostSendingStore.ListForSenderAsync(CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<SenderPost>>(null, HttpMethod.Get, "repo/publishing/sender/posts", null, ct).ConfigureAwait(false));

    Task<Result<PostForSending>> IPostSendingStore.ReadScheduledAsync(Guid postId, ReadScheduledPostCommand command, CancellationToken ct) =>
        SendAsync<PostForSending>(null, HttpMethod.Post, $"repo/publishing/sender/posts/{postId}/read", command, ct);

    Task<Result<Post>> IPostSendingStore.PrepareAsync(Guid postId, PreparePostCommand command, CancellationToken ct) =>
        SendAsync<Post>(null, HttpMethod.Post, $"repo/publishing/sender/posts/{postId}/prepare", command, ct);

    Task<Result<PostForSending>> IPostSendingStore.ClaimAsync(Guid postId, ClaimPostCommand command, CancellationToken ct) =>
        SendAsync<PostForSending>(null, HttpMethod.Post, $"repo/publishing/sender/posts/{postId}/claim", command, ct);

    Task<Result<Post>> IPostSendingStore.FinishAsync(Guid postId, FinishPostCommand command, CancellationToken ct) =>
        SendAsync<Post>(null, HttpMethod.Post, $"repo/publishing/sender/posts/{postId}/finish", command, ct);

    async Task<Result<IReadOnlyList<Post>>> IPostSendingStore.FailStaleAsync(FailStalePostsCommand command, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<Post>>(null, HttpMethod.Post, "repo/publishing/sender/posts/fail-stale", command, ct).ConfigureAwait(false));

    // ----- Connected accounts -----

    async Task<Result<IReadOnlyList<SocialAccount>>> ISocialAccountStore.ListAsync(Guid workspaceId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<SocialAccount>>(workspaceId, HttpMethod.Get, "repo/publishing/accounts", null, ct).ConfigureAwait(false));

    Task<Result<SocialAccount>> ISocialAccountStore.ConnectAsync(Guid workspaceId, ConnectSocialAccountCommand command, CancellationToken ct) =>
        SendAsync<SocialAccount>(workspaceId, HttpMethod.Post, "repo/publishing/accounts", command, ct);

    Task<Result<SocialAccount>> ISocialAccountStore.ConnectDemoAsync(Guid workspaceId, ConnectDemoAccountCommand command, CancellationToken ct) =>
        SendAsync<SocialAccount>(workspaceId, HttpMethod.Post, "repo/publishing/accounts/demo", command, ct);

    Task<Result<DisconnectedSocialAccount>> ISocialAccountStore.DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct) =>
        SendAsync<DisconnectedSocialAccount>(workspaceId, HttpMethod.Delete, $"repo/publishing/accounts/{accountId}", null, ct);

    Task<Result<SocialAccountTokens>> ISocialAccountStore.GetTokensAsync(Guid workspaceId, Guid accountId, CancellationToken ct) =>
        SendAsync<SocialAccountTokens>(workspaceId, HttpMethod.Get, $"repo/publishing/accounts/{accountId}/tokens", null, ct);

    Task<Result<SocialAccountTokens>> ISocialAccountStore.GetTokensForSenderAsync(Guid accountId, CancellationToken ct) =>
        SendAsync<SocialAccountTokens>(null, HttpMethod.Get, $"repo/publishing/sender/accounts/{accountId}/tokens", null, ct);

    Task<Result<SocialAccountTokens>> ISocialAccountStore.RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct) =>
        SendAsync<SocialAccountTokens>(null, HttpMethod.Post, $"repo/publishing/sender/accounts/{accountId}/renew", command, ct);

    Task<Result<SocialAccount>> ISocialAccountStore.MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct) =>
        SendAsync<SocialAccount>(null, HttpMethod.Post, $"repo/publishing/sender/accounts/{accountId}/needs-reconnect", command, ct);

    Task<Result<RemovedPublishingAccounts>> ISocialAccountStore.RemoveByPlatformUserAsync(RemovePublishingAccountsByPlatformUserCommand command, CancellationToken ct) =>
        SendAsync<RemovedPublishingAccounts>(null, HttpMethod.Post, "repo/publishing/accounts/remove-by-platform-user", command, ct);

    // ----- Data Protection keys -----

    async Task<Result<IReadOnlyList<DataProtectionKeyRecord>>> IDataProtectionKeyStore.ListAsync(CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<DataProtectionKeyRecord>>(null, HttpMethod.Get, "repo/publishing/data-protection-keys", null, ct).ConfigureAwait(false));

    Task<Result<DataProtectionKeyRecord>> IDataProtectionKeyStore.StoreAsync(StoreDataProtectionKeyCommand command, CancellationToken ct) =>
        SendAsync<DataProtectionKeyRecord>(null, HttpMethod.Post, "repo/publishing/data-protection-keys", command, ct);

    // ----- Publishing step failures -----

    Task<Result<PublishingStepFailure>> IPublishingStepFailureStore.RecordAsync(RecordPublishingStepFailureCommand command, CancellationToken ct) =>
        SendAsync<PublishingStepFailure>(null, HttpMethod.Post, "repo/publishing/step-failures", command, ct);

    async Task<Result<IReadOnlyList<PublishingStepFailure>>> IPublishingStepFailureStore.ListAsync(Guid? workspaceId, int limit, CancellationToken ct)
    {
        var query = workspaceId is { } id
            ? $"?workspaceId={Uri.EscapeDataString(id.ToString("D"))}&limit={Num(limit)}"
            : $"?limit={Num(limit)}";
        return AsReadOnly(await SendAsync<List<PublishingStepFailure>>(null, HttpMethod.Get, $"repo/publishing/step-failures{query}", null, ct).ConfigureAwait(false));
    }

    // ----- Publishing maintenance -----

    Task<Result<PublishingPurgeResult>> IPublishingMaintenanceStore.PurgeExpiredAsync(PublishingPurgeCommand command, CancellationToken ct) =>
        SendAsync<PublishingPurgeResult>(null, HttpMethod.Post, "repo/publishing/maintenance/purge", command, ct);

    // ----- Shared YouTube daily quota ledger -----

    Task<Result<YouTubeQuotaReservation>> IYouTubeQuotaStore.ReserveAsync(ReserveYouTubeQuotaCommand command, CancellationToken ct) =>
        SendAsync<YouTubeQuotaReservation>(null, HttpMethod.Post, "repo/publishing/youtube-quota/reserve", command, ct);

    Task<Result<YouTubeQuotaUsage>> IYouTubeQuotaStore.GetUsageAsync(DateOnly quotaDay, Guid workspaceId, CancellationToken ct) =>
        SendAsync<YouTubeQuotaUsage>(null, HttpMethod.Get, $"repo/publishing/youtube-quota/{quotaDay:yyyy-MM-dd}/{workspaceId}", null, ct);

    // ----- Approvals, comments and external review links -----

    Task<Result<GeekApplication.Models.ContentCreator.MultiAgent.AgentRunDraft>> IDraftApprovalStore.TransitionReviewAsync(
        Guid workspaceId, Guid draftId, TransitionDraftReviewCommand command, CancellationToken ct) =>
        SendAsync<GeekApplication.Models.ContentCreator.MultiAgent.AgentRunDraft>(
            workspaceId, HttpMethod.Post, $"repo/publishing/drafts/{draftId}/transition", command, ct);

    async Task<Result<IReadOnlyList<ApprovalEvent>>> IDraftApprovalStore.ListApprovalEventsAsync(Guid workspaceId, Guid draftId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<ApprovalEvent>>(workspaceId, HttpMethod.Get, $"repo/publishing/drafts/{draftId}/approval-events", null, ct).ConfigureAwait(false));

    async Task<Result<IReadOnlyList<DraftComment>>> IDraftApprovalStore.ListCommentsAsync(Guid workspaceId, Guid draftId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<DraftComment>>(workspaceId, HttpMethod.Get, $"repo/publishing/drafts/{draftId}/comments", null, ct).ConfigureAwait(false));

    Task<Result<DraftComment>> IDraftApprovalStore.AddCommentAsync(Guid workspaceId, Guid draftId, CreateDraftCommentCommand command, CancellationToken ct) =>
        SendAsync<DraftComment>(workspaceId, HttpMethod.Post, $"repo/publishing/drafts/{draftId}/comments", command, ct);

    Task<Result<DraftComment>> IDraftApprovalStore.ResolveCommentAsync(Guid workspaceId, Guid draftId, Guid commentId, ResolveDraftCommentCommand command, CancellationToken ct) =>
        SendAsync<DraftComment>(workspaceId, HttpMethod.Put, $"repo/publishing/drafts/{draftId}/comments/{commentId}/resolve", command, ct);

    Task<Result<ClientReviewLink>> IClientReviewLinkStore.CreateAsync(Guid workspaceId, CreateClientReviewLinkCommand command, CancellationToken ct) =>
        SendAsync<ClientReviewLink>(workspaceId, HttpMethod.Post, "repo/publishing/review-links", command, ct);

    async Task<Result<IReadOnlyList<ClientReviewLink>>> IClientReviewLinkStore.ListAsync(Guid workspaceId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<ClientReviewLink>>(workspaceId, HttpMethod.Get, "repo/publishing/review-links", null, ct).ConfigureAwait(false));

    Task<Result<ClientReviewLink>> IClientReviewLinkStore.RevokeAsync(Guid workspaceId, Guid linkId, CancellationToken ct) =>
        SendAsync<ClientReviewLink>(workspaceId, HttpMethod.Post, $"repo/publishing/review-links/{linkId}/revoke", null, ct);

    Task<Result<ClientReviewLinkLookup>> IClientReviewLinkStore.GetByTokenHashAsync(string tokenHash, CancellationToken ct) =>
        SendAsync<ClientReviewLinkLookup>(null, HttpMethod.Get, $"repo/publishing/review-links/by-token-hash/{Uri.EscapeDataString(tokenHash)}", null, ct);

    // ----- A sign-in's offer, held while the person chooses -----

    Task<Result<HeldConnectChoice>> IConnectChoiceStore.HoldAsync(Guid workspaceId, HoldConnectChoiceCommand command, CancellationToken ct) =>
        SendAsync<HeldConnectChoice>(workspaceId, HttpMethod.Post, "repo/publishing/connect-choices", command, ct);

    Task<Result<HeldConnectChoice>> IConnectChoiceStore.GetAsync(Guid workspaceId, Guid choiceId, CancellationToken ct) =>
        SendAsync<HeldConnectChoice>(workspaceId, HttpMethod.Get, $"repo/publishing/connect-choices/{choiceId}", null, ct);

    Task<Result<HeldConnectChoice>> IConnectChoiceStore.TakeAsync(Guid workspaceId, Guid choiceId, CancellationToken ct) =>
        SendAsync<HeldConnectChoice>(workspaceId, HttpMethod.Post, $"repo/publishing/connect-choices/{choiceId}/take", null, ct);

    // ----- Analytics snapshots, metric sync checkpoints, and repurposing lineage -----

    async Task<Result<IReadOnlyList<MetricSyncSchedule>>> IAnalyticsStore.EnqueueCheckpointsAsync(
        Guid workspaceId, EnqueueMetricCheckpointsCommand command, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<MetricSyncSchedule>>(workspaceId, HttpMethod.Post, "repo/publishing/analytics/schedules/enqueue", command, ct).ConfigureAwait(false));

    async Task<Result<IReadOnlyList<MetricSyncSchedule>>> IAnalyticsStore.ListPendingSchedulesAsync(CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<MetricSyncSchedule>>(null, HttpMethod.Get, "repo/publishing/analytics/schedules/pending", null, ct).ConfigureAwait(false));

    Task<Result<int>> IAnalyticsStore.FailStaleSchedulesAsync(FailStaleMetricSyncsCommand command, CancellationToken ct) =>
        SendAsync<int>(null, HttpMethod.Post, "repo/publishing/analytics/schedules/fail-stale", command, ct);

    Task<Result<MetricSyncTarget>> IAnalyticsStore.ClaimScheduleAsync(Guid scheduleId, ClaimMetricSyncCommand command, CancellationToken ct) =>
        SendAsync<MetricSyncTarget>(null, HttpMethod.Post, $"repo/publishing/analytics/schedules/{scheduleId}/claim", command, ct);

    Task<Result<MetricSyncSchedule>> IAnalyticsStore.CompleteScheduleAsync(Guid scheduleId, CompleteMetricSyncCommand command, CancellationToken ct) =>
        SendAsync<MetricSyncSchedule>(null, HttpMethod.Post, $"repo/publishing/analytics/schedules/{scheduleId}/complete", command, ct);

    Task<Result<PostMetricSnapshot>> IAnalyticsStore.RecordSnapshotAsync(Guid workspaceId, RecordPostMetricSnapshotCommand command, CancellationToken ct) =>
        SendAsync<PostMetricSnapshot>(workspaceId, HttpMethod.Post, "repo/publishing/analytics/snapshots", command, ct);

    Task<Result<AnalyticsOverview>> IAnalyticsStore.GetOverviewAsync(Guid workspaceId, int? days, CancellationToken ct) =>
        SendAsync<AnalyticsOverview>(workspaceId, HttpMethod.Get, days.HasValue ? $"repo/publishing/analytics/overview?days={Num(days.Value)}" : "repo/publishing/analytics/overview", null, ct);

    Task<Result<FormatAnalyticsReport>> IAnalyticsStore.GetFormatsAsync(Guid workspaceId, int? days, CancellationToken ct) =>
        SendAsync<FormatAnalyticsReport>(workspaceId, HttpMethod.Get, days.HasValue ? $"repo/publishing/analytics/formats?days={Num(days.Value)}" : "repo/publishing/analytics/formats", null, ct);

    Task<Result<LineageAnalyticsReport>> IAnalyticsStore.GetLineageAsync(Guid workspaceId, int? days, CancellationToken ct) =>
        SendAsync<LineageAnalyticsReport>(workspaceId, HttpMethod.Get, days.HasValue ? $"repo/publishing/analytics/lineage?days={Num(days.Value)}" : "repo/publishing/analytics/lineage", null, ct);

    // ----- Unified Social Inbox -----

    async Task<Result<IReadOnlyList<WebhookAccountTarget>>> IInboxStore.FindWebhookAccountsAsync(string platform, string platformAccountId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<WebhookAccountTarget>>(
            null, HttpMethod.Get,
            $"repo/publishing/inbox/webhook-accounts?platform={Uri.EscapeDataString(platform)}&platformAccountId={Uri.EscapeDataString(platformAccountId)}",
            null, ct).ConfigureAwait(false));

    Task<Result<UpsertInboxMessageResult>> IInboxStore.UpsertMessageAsync(Guid workspaceId, UpsertInboxMessageCommand command, CancellationToken ct) =>
        SendAsync<UpsertInboxMessageResult>(workspaceId, HttpMethod.Post, "repo/publishing/inbox/messages", command, ct);

    async Task<Result<IReadOnlyList<InboxThread>>> IInboxStore.ListThreadsAsync(
        Guid workspaceId, string? status, string? platform, Guid? assignedToUserId, bool slaBreachedOnly, int limit, CancellationToken ct, string? channelType)
    {
        var qs = new List<string> { $"limit={Num(limit)}" };
        if (!string.IsNullOrWhiteSpace(status)) qs.Add($"status={Uri.EscapeDataString(status)}");
        if (!string.IsNullOrWhiteSpace(platform)) qs.Add($"platform={Uri.EscapeDataString(platform)}");
        if (!string.IsNullOrWhiteSpace(channelType)) qs.Add($"channelType={Uri.EscapeDataString(channelType)}");
        if (assignedToUserId is { } assignee) qs.Add($"assignedToUserId={assignee:D}");
        if (slaBreachedOnly) qs.Add("slaBreachedOnly=true");
        return AsReadOnly(await SendAsync<List<InboxThread>>(
            workspaceId, HttpMethod.Get, $"repo/publishing/inbox/threads?{string.Join("&", qs)}", null, ct).ConfigureAwait(false));
    }

    Task<Result<InboxThread>> IInboxStore.MarkThreadReadAsync(Guid workspaceId, Guid threadId, CancellationToken ct) =>
        SendAsync<InboxThread>(workspaceId, HttpMethod.Post, $"repo/publishing/inbox/threads/{threadId}/read", null, ct);

    Task<Result<InboxThreadDetail>> IInboxStore.GetThreadDetailAsync(Guid workspaceId, Guid threadId, CancellationToken ct) =>
        SendAsync<InboxThreadDetail>(workspaceId, HttpMethod.Get, $"repo/publishing/inbox/threads/{threadId}", null, ct);

    Task<Result<InboxThread>> IInboxStore.AssignThreadAsync(Guid workspaceId, Guid threadId, AssignInboxThreadCommand command, CancellationToken ct) =>
        SendAsync<InboxThread>(workspaceId, HttpMethod.Put, $"repo/publishing/inbox/threads/{threadId}/assign", command, ct);

    Task<Result<InboxThread>> IInboxStore.UpdateThreadStatusAsync(Guid workspaceId, Guid threadId, UpdateInboxThreadStatusCommand command, CancellationToken ct) =>
        SendAsync<InboxThread>(workspaceId, HttpMethod.Put, $"repo/publishing/inbox/threads/{threadId}/status", command, ct);

    Task<Result<InboxThread>> IInboxStore.AcquireLockAsync(Guid workspaceId, Guid threadId, AcquireInboxLockCommand command, CancellationToken ct) =>
        SendAsync<InboxThread>(workspaceId, HttpMethod.Post, $"repo/publishing/inbox/threads/{threadId}/lock", command, ct);

    Task<Result<InboxThread>> IInboxStore.ReleaseLockAsync(Guid workspaceId, Guid threadId, ReleaseInboxLockCommand command, CancellationToken ct) =>
        SendAsync<InboxThread>(workspaceId, HttpMethod.Post, $"repo/publishing/inbox/threads/{threadId}/unlock", command, ct);

    Task<Result<InboxThreadDetail>> IInboxStore.RecordOutboundReplyAsync(Guid workspaceId, Guid threadId, RecordOutboundReplyCommand command, CancellationToken ct) =>
        SendAsync<InboxThreadDetail>(workspaceId, HttpMethod.Post, $"repo/publishing/inbox/threads/{threadId}/reply", command, ct);

    async Task<Result<IReadOnlyList<InboxSlaCandidate>>> IInboxStore.ListPendingSlaAsync(CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<InboxSlaCandidate>>(null, HttpMethod.Get, "repo/publishing/inbox/sla/pending", null, ct).ConfigureAwait(false));

    Task<Result<InboxThread>> IInboxStore.MarkSlaBreachedAsync(Guid threadId, MarkInboxSlaBreachedCommand command, CancellationToken ct) =>
        SendAsync<InboxThread>(null, HttpMethod.Post, $"repo/publishing/inbox/sla/{threadId}/breach", command, ct);

    async Task<Result<IReadOnlyList<InboxSavedReply>>> IInboxStore.ListSavedRepliesAsync(Guid workspaceId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<InboxSavedReply>>(workspaceId, HttpMethod.Get, "repo/publishing/inbox/saved-replies", null, ct).ConfigureAwait(false));

    Task<Result<InboxSavedReply>> IInboxStore.CreateSavedReplyAsync(Guid workspaceId, SaveInboxSavedReplyCommand command, CancellationToken ct) =>
        SendAsync<InboxSavedReply>(workspaceId, HttpMethod.Post, "repo/publishing/inbox/saved-replies", command, ct);

    Task<Result<InboxSavedReply>> IInboxStore.UpdateSavedReplyAsync(Guid workspaceId, Guid replyId, SaveInboxSavedReplyCommand command, CancellationToken ct) =>
        SendAsync<InboxSavedReply>(workspaceId, HttpMethod.Put, $"repo/publishing/inbox/saved-replies/{replyId}", command, ct);

    Task<Result<bool>> IInboxStore.DeleteSavedReplyAsync(Guid workspaceId, Guid replyId, CancellationToken ct) =>
        SendAsync<bool>(workspaceId, HttpMethod.Delete, $"repo/publishing/inbox/saved-replies/{replyId}", null, ct);

    // ----- Inbox Triage & Grounded Reply Drafts -----

    Task<Result<InboxTriageView>> IInboxTriageStore.SaveAsync(Guid workspaceId, SaveInboxTriageCommand command, CancellationToken ct) =>
        SendAsync<InboxTriageView>(workspaceId, HttpMethod.Post, "repo/publishing/inbox/triage", command, ct);

    Task<Result<InboxTriageView>> IInboxTriageStore.GetLatestForThreadAsync(Guid workspaceId, Guid threadId, CancellationToken ct) =>
        SendAsync<InboxTriageView>(workspaceId, HttpMethod.Get, $"repo/publishing/inbox/triage/threads/{threadId}", null, ct);

    // ----- Listening Digests & Content Ideas (migration 0145) -----

    Task<Result<SaveListeningDigestResult>> IListeningIdeasStore.SaveDigestWithIdeasAsync(
        Guid workspaceId, SaveListeningDigestCommand command, CancellationToken ct) =>
        SendAsync<SaveListeningDigestResult>(workspaceId, HttpMethod.Post, $"repo/workspaces/{workspaceId}/publishing/ideas/digests", command, ct);

    async Task<Result<IReadOnlyList<ContentIdea>>> IListeningIdeasStore.ListIdeasAsync(
        Guid workspaceId, string? status, int limit, CancellationToken ct)
    {
        var query = string.IsNullOrWhiteSpace(status)
            ? $"?limit={Num(limit)}"
            : $"?status={Uri.EscapeDataString(status)}&limit={Num(limit)}";
        return AsReadOnly(await SendAsync<List<ContentIdea>>(
            workspaceId, HttpMethod.Get, $"repo/workspaces/{workspaceId}/publishing/ideas{query}", null, ct).ConfigureAwait(false));
    }

    Task<Result<ContentIdea>> IListeningIdeasStore.GetIdeaAsync(Guid workspaceId, Guid ideaId, CancellationToken ct) =>
        SendAsync<ContentIdea>(workspaceId, HttpMethod.Get, $"repo/workspaces/{workspaceId}/publishing/ideas/{ideaId}", null, ct);

    async Task<Result<IReadOnlyList<ListeningDigest>>> IListeningIdeasStore.ListDigestsAsync(
        Guid workspaceId, int limit, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<ListeningDigest>>(
            workspaceId, HttpMethod.Get, $"repo/workspaces/{workspaceId}/publishing/ideas/digests?limit={Num(limit)}", null, ct).ConfigureAwait(false));

    Task<Result<ContentIdea>> IListeningIdeasStore.UpdateIdeaStatusAsync(
        Guid workspaceId, Guid ideaId, UpdateContentIdeaStatusCommand command, CancellationToken ct) =>
        SendAsync<ContentIdea>(workspaceId, HttpMethod.Put, $"repo/workspaces/{workspaceId}/publishing/ideas/{ideaId}/status", command, ct);

    Task<Result<ContentIdea>> IListeningIdeasStore.MarkIdeaPromotedAsync(
        Guid workspaceId, Guid ideaId, PromoteContentIdeaCommand command, CancellationToken ct) =>
        SendAsync<ContentIdea>(workspaceId, HttpMethod.Post, $"repo/workspaces/{workspaceId}/publishing/ideas/{ideaId}/promote", command, ct);

    async Task<Result<IReadOnlyList<InboxIntentAggregate>>> IListeningIdeasStore.GetRecentInboxIntentAggregatesAsync(
        Guid workspaceId, int days, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<InboxIntentAggregate>>(
            workspaceId, HttpMethod.Get, $"repo/workspaces/{workspaceId}/publishing/ideas/signals/inbox-aggregates?days={Num(days)}", null, ct).ConfigureAwait(false));

    Task<Result<RecentWorkspaceCopyCorpus>> IListeningIdeasStore.GetRecentDeduplicationCorpusAsync(
        Guid workspaceId, int days, CancellationToken ct) =>
        SendAsync<RecentWorkspaceCopyCorpus>(
            workspaceId, HttpMethod.Get, $"repo/workspaces/{workspaceId}/publishing/ideas/signals/dedup-corpus?days={Num(days)}", null, ct);

    async Task<Result<IReadOnlyList<ScheduledListeningWorkspace>>> IListeningIdeasStore.ListWorkspacesForScheduledDigestAsync(
        CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<ScheduledListeningWorkspace>>(
            null, HttpMethod.Get, "repo/publishing/ideas/scheduled-workspaces", null, ct).ConfigureAwait(false));

    // ----- Strategy Reports (migration 0146) -----

    async Task<Result<IReadOnlyList<PublishedPostPerformanceRow>>> IStrategyReportStore.ListPublishedPerformanceAsync(
        Guid workspaceId, int? days, CancellationToken ct)
    {
        var query = days is { } d ? $"?days={Num(d)}" : "";
        return AsReadOnly(await SendAsync<List<PublishedPostPerformanceRow>>(
            workspaceId, HttpMethod.Get, $"repo/publishing/strategy/{workspaceId}/performance{query}", null, ct).ConfigureAwait(false));
    }

    Task<Result<StrategyReport>> IStrategyReportStore.SaveAsync(
        Guid workspaceId, SaveStrategyReportCommand command, CancellationToken ct) =>
        SendAsync<StrategyReport>(workspaceId, HttpMethod.Post, $"repo/publishing/strategy/{workspaceId}/reports", command, ct);

    Task<Result<StrategyReport>> IStrategyReportStore.GetLatestAsync(Guid workspaceId, CancellationToken ct) =>
        SendAsync<StrategyReport>(workspaceId, HttpMethod.Get, $"repo/publishing/strategy/{workspaceId}/reports/latest", null, ct);

    async Task<Result<IReadOnlyList<StrategyReport>>> IStrategyReportStore.ListAsync(
        Guid workspaceId, int limit, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<StrategyReport>>(
            workspaceId, HttpMethod.Get, $"repo/publishing/strategy/{workspaceId}/reports?limit={Num(limit)}", null, ct).ConfigureAwait(false));

    // ----- Smart Queues & Evergreen Recycling (migration 0146) -----

    async Task<Result<IReadOnlyList<SmartQueueDetail>>> ISmartQueueStore.ListAsync(Guid workspaceId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<SmartQueueDetail>>(
            workspaceId, HttpMethod.Get, $"repo/publishing/queues/{workspaceId}", null, ct).ConfigureAwait(false));

    Task<Result<SmartQueueDetail>> ISmartQueueStore.GetAsync(Guid workspaceId, Guid queueId, CancellationToken ct) =>
        SendAsync<SmartQueueDetail>(workspaceId, HttpMethod.Get, $"repo/publishing/queues/{workspaceId}/{queueId}", null, ct);

    Task<Result<SmartQueueDetail>> ISmartQueueStore.CreateAsync(
        Guid workspaceId, CreateSmartQueueCommand command, CancellationToken ct) =>
        SendAsync<SmartQueueDetail>(workspaceId, HttpMethod.Post, $"repo/publishing/queues/{workspaceId}", command, ct);

    Task<Result<SmartQueueDetail>> ISmartQueueStore.UpdateAsync(
        Guid workspaceId, Guid queueId, UpdateSmartQueueCommand command, CancellationToken ct) =>
        SendAsync<SmartQueueDetail>(workspaceId, HttpMethod.Put, $"repo/publishing/queues/{workspaceId}/{queueId}", command, ct);

    Task<Result<SmartQueue>> ISmartQueueStore.SetPausedAsync(
        Guid workspaceId, Guid queueId, SetSmartQueuePausedCommand command, CancellationToken ct) =>
        SendAsync<SmartQueue>(workspaceId, HttpMethod.Put, $"repo/publishing/queues/{workspaceId}/{queueId}/pause", command, ct);

    Task<Result<bool>> ISmartQueueStore.DeleteAsync(Guid workspaceId, Guid queueId, CancellationToken ct) =>
        SendAsync<bool>(workspaceId, HttpMethod.Delete, $"repo/publishing/queues/{workspaceId}/{queueId}", null, ct);

    async Task<Result<IReadOnlyList<SmartQueueSlot>>> ISmartQueueStore.ReplaceSlotsAsync(
        Guid workspaceId, Guid queueId, ReplaceSmartQueueSlotsCommand command, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<SmartQueueSlot>>(
            workspaceId, HttpMethod.Put, $"repo/publishing/queues/{workspaceId}/{queueId}/slots", command, ct).ConfigureAwait(false));

    Task<Result<SmartQueueItem>> ISmartQueueStore.EnqueueItemAsync(
        Guid workspaceId, Guid queueId, EnqueueSmartQueueItemCommand command, CancellationToken ct) =>
        SendAsync<SmartQueueItem>(workspaceId, HttpMethod.Post, $"repo/publishing/queues/{workspaceId}/{queueId}/items", command, ct);

    Task<Result<bool>> ISmartQueueStore.RemoveItemAsync(Guid workspaceId, Guid queueId, Guid itemId, CancellationToken ct) =>
        SendAsync<bool>(workspaceId, HttpMethod.Delete, $"repo/publishing/queues/{workspaceId}/{queueId}/items/{itemId}", null, ct);

    Task<Result<SmartQueueItem>> ISmartQueueStore.MarkItemScheduledAsync(
        Guid workspaceId, Guid queueId, Guid itemId, MarkSmartQueueItemScheduledCommand command, CancellationToken ct) =>
        SendAsync<SmartQueueItem>(
            workspaceId, HttpMethod.Post, $"repo/publishing/queues/{workspaceId}/{queueId}/items/{itemId}/scheduled", command, ct);

    Task<Result<RecycledDraftResult>> ISmartQueueStore.RecycleItemToWaitingDraftAsync(
        Guid workspaceId, RecycleSmartQueueItemCommand command, CancellationToken ct) =>
        SendAsync<RecycledDraftResult>(workspaceId, HttpMethod.Post, $"repo/publishing/queues/{workspaceId}/recycle", command, ct);

    async Task<Result<IReadOnlyList<DueEvergreenRecycle>>> ISmartQueueStore.ListPendingEvergreenRecyclesAsync(CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<DueEvergreenRecycle>>(
            null, HttpMethod.Get, "repo/publishing/queues/evergreen/pending", null, ct).ConfigureAwait(false));

    async Task<Result<IReadOnlyList<DateTimeOffset>>> ISmartQueueStore.ListOccupiedAccountTimesAsync(
        Guid workspaceId, Guid accountId, DateTimeOffset fromUtc, CancellationToken ct)
    {
        var iso = Uri.EscapeDataString(fromUtc.ToUniversalTime().ToString("O"));
        return AsReadOnly(await SendAsync<List<DateTimeOffset>>(
            workspaceId, HttpMethod.Get, $"repo/publishing/queues/{workspaceId}/accounts/{accountId}/occupied?fromUtc={iso}", null, ct).ConfigureAwait(false));
    }
}
