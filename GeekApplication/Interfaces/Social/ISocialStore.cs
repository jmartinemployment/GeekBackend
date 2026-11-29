using GeekApplication.Models.Social;

namespace GeekApplication.Interfaces.Social;

/// <summary>
/// The geek_social store. GeekRepository implements it over its own Postgres and GeekAPI calls it
/// over HTTP (repo/social/*), so both sides read the same contract. Every method answers a Result
/// carrying a <see cref="SocialFailureCodes"/> value on failure: a store that is down is a
/// failure the caller sees, never an empty list or a null that looks like "nothing there".
/// </summary>
public interface ISocialStore
{
    // Every method below that takes a tenantId reads and writes only that tenant's rows. A row of another
    // tenant answers not_found, never forbidden, so the answer does not say whether it exists. The methods
    // without a tenantId are platform operations (a webhook, the purge, recovery after a restart): they have
    // no signed-in person, and each finds or reports the tenant itself.

    // Tenants. One per signed-in person (the GeekOAuth user id), made explicitly and never on first read.
    Task<Result<SocialTenant>> GetTenantByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<Result<SocialTenant>> GetTenantAsync(Guid tenantId, CancellationToken ct = default);
    Task<Result<SocialTenant>> CreateTenantAsync(CreateSocialTenantCommand command, CancellationToken ct = default);

    /// <summary>Records that the tenant accepted the AI terms. Until then none of the tenant's content may reach the AI.</summary>
    Task<Result<SocialTenant>> AcceptAiTermsAsync(Guid tenantId, DateTime at, CancellationToken ct = default);

    // Accounts. A token is only ever ciphertext here.
    Task<Result<SocialAccount>> ConnectAccountAsync(Guid tenantId, ConnectSocialAccountCommand command, CancellationToken ct = default);
    Task<Result<IReadOnlyList<SocialAccount>>> ListAccountsAsync(Guid tenantId, CancellationToken ct = default);
    Task<Result<SocialAccount>> GetAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct = default);
    Task<Result<SocialAccountCredential>> GetCredentialAsync(Guid tenantId, Guid accountId, CancellationToken ct = default);
    Task<Result<SocialAccount>> StoreTokenAsync(Guid tenantId, Guid accountId, StoreSocialTokenCommand command, CancellationToken ct = default);
    Task<Result<SocialAccount>> MarkReconnectRequiredAsync(Guid tenantId, Guid accountId, CancellationToken ct = default);
    Task<Result<SocialAccount>> UpdateSettingsAsync(Guid tenantId, Guid accountId, UpdateSocialAccountSettingsCommand command, CancellationToken ct = default);

    // Business logins. A customer's business token (Meta's system-user token) and the ad accounts, pixels and
    // catalogs it reaches. The token is only ever ciphertext here. A business belongs to one tenant.

    /// <summary>Stores the business login, or replaces the token of one already connected. Another tenant's business is a conflict, never named.</summary>
    Task<Result<BusinessConnection>> ConnectBusinessAsync(Guid tenantId, ConnectBusinessCommand command, CancellationToken ct = default);

    /// <summary>Replaces the whole set of assets stored under the business with the set the platform just listed.</summary>
    Task<Result<IReadOnlyList<BusinessAsset>>> ReplaceBusinessAssetsAsync(Guid tenantId, Guid businessConnectionId, ReplaceBusinessAssetsCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<BusinessConnection>>> ListBusinessConnectionsAsync(Guid tenantId, CancellationToken ct = default);
    Task<Result<IReadOnlyList<BusinessAsset>>> ListBusinessAssetsAsync(Guid tenantId, CancellationToken ct = default);
    Task<Result<BusinessCredential>> GetBusinessCredentialAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct = default);

    /// <summary>Replaces the business token with a renewed one and marks the business connected.</summary>
    Task<Result<BusinessConnection>> StoreBusinessTokenAsync(Guid tenantId, Guid businessConnectionId, StoreSocialTokenCommand command, CancellationToken ct = default);

    /// <summary>Marks the business reconnect_required: its platform refused the token, so nothing is read with it until the customer connects again.</summary>
    Task<Result<BusinessConnection>> MarkBusinessReconnectRequiredAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct = default);

    // Posts
    Task<Result<SocialPost>> RecordPostAsync(Guid tenantId, RecordSocialPostCommand command, CancellationToken ct = default);
    Task<Result<IReadOnlyList<SocialPost>>> ListPostsAsync(Guid tenantId, Guid accountId, int limit, CancellationToken ct = default);

    // Engagement events. A platform delivers the same event more than once.

    /// <summary>True when this call stored the event, false when it was already stored (a redelivery). Either way the store holds exactly one.</summary>
    Task<Result<bool>> RecordEventAsync(EngagementEvent engagementEvent, CancellationToken ct = default);

    /// <summary>The event with its text and author name, or without them once their retention has run out.</summary>
    Task<Result<EngagementEvent>> GetEventAsync(Guid tenantId, Guid eventId, CancellationToken ct = default);

    /// <summary>
    /// Events by where Triage left them: a <see cref="TriageOutcomes"/> filter value, where
    /// <see cref="TriageOutcomes.Untriaged"/> is the comment events with no outcome yet, oldest first, for
    /// recovery after a restart. Any other filter is newest first. Text and names past their retention
    /// are never returned.
    /// </summary>
    Task<Result<IReadOnlyList<EngagementEvent>>> ListEventsAsync(Guid tenantId, string triageState, Guid? accountId, int limit, CancellationToken ct = default);

    /// <summary>
    /// One event with the tenant that owns it, found without a tenant. A webhook wake carries only the event id,
    /// and the orchestrator reads it once to learn the tenant before handling it; nothing a person asks for does.
    /// </summary>
    Task<Result<EngagementEvent>> GetEventAcrossTenantsAsync(Guid eventId, CancellationToken ct = default);

    /// <summary>
    /// The comment events no tenant's Triage has decided, oldest first, across every tenant, each carrying its
    /// <see cref="EngagementEvent.TenantId"/>. Recovery after a restart reads it; nothing else does.
    /// </summary>
    Task<Result<IReadOnlyList<EngagementEvent>>> ListUntriagedEventsAsync(int limit, CancellationToken ct = default);

    /// <summary>
    /// Records what Triage decided on a comment event. It lands from no outcome, or from one an operator
    /// may re-run (<see cref="TriageOutcomes.Rerunnable"/>); a decided event answers conflict. Only
    /// comment_created events are triaged.
    /// </summary>
    Task<Result<EngagementEvent>> RecordTriageOutcomeAsync(Guid tenantId, Guid eventId, RecordTriageOutcomeCommand command, CancellationToken ct = default);

    // Reply drafts
    Task<Result<ReplyDraft>> CreateDraftAsync(Guid tenantId, CreateReplyDraftCommand command, CancellationToken ct = default);
    Task<Result<ReplyDraft>> GetDraftAsync(Guid tenantId, Guid draftId, CancellationToken ct = default);
    Task<Result<IReadOnlyList<ReplyDraft>>> ListDraftsAsync(Guid tenantId, string? status, Guid? accountId, int limit, CancellationToken ct = default);

    /// <summary>
    /// The drafts in one state across every tenant, oldest first, each carrying its <see cref="ReplyDraft.TenantId"/>.
    /// The background sweep that retries held sends reads it; nothing a person asks for does.
    /// </summary>
    Task<Result<IReadOnlyList<ReplyDraft>>> ListDraftsAcrossTenantsAsync(string status, int limit, CancellationToken ct = default);

    Task<Result<ReplyDraft>> EditDraftAsync(Guid tenantId, Guid draftId, EditReplyDraftCommand command, CancellationToken ct = default);
    Task<Result<ReplyDraft>> TransitionDraftAsync(Guid tenantId, Guid draftId, TransitionReplyDraftCommand command, CancellationToken ct = default);

    // Audit
    Task<Result<ActionAudit>> RecordAuditAsync(Guid tenantId, ActionAudit audit, CancellationToken ct = default);
    Task<Result<IReadOnlyList<ActionAudit>>> ListAuditAsync(Guid tenantId, Guid? accountId, int limit, CancellationToken ct = default);

    // Status

    /// <summary>
    /// Keeps a step GeekSocial could not complete, for the status page: the tenant's own when the command names one,
    /// every tenant's when it names none. Kept for <see cref="SocialStepFailures.Retention"/>.
    /// </summary>
    Task<Result<SocialStepFailure>> RecordStepFailureAsync(RecordSocialStepFailureCommand command, CancellationToken ct = default);

    /// <summary>
    /// The tenant's comment and draft counts, and up to <paramref name="failureLimit"/> kept failures, its own and those
    /// that belong to no one tenant, newest first. Nothing of another tenant is counted or listed.
    /// </summary>
    Task<Result<SocialTenantStatus>> GetTenantStatusAsync(Guid tenantId, int failureLimit, CancellationToken ct = default);

    // Held posts. A post written once and sent at a chosen time. GeekAPI keeps one in-memory timer per queued post;
    // the store is the source of truth and decides, in one conditional statement, who may cancel or claim a post.

    /// <summary>Stores a post and its targets as one unit, queued. A target whose account is not the tenant's answers not_found and nothing is stored.</summary>
    Task<Result<HeldPost>> HoldPostAsync(Guid tenantId, HoldPostCommand command, CancellationToken ct = default);

    /// <summary>The tenant's held posts with their targets, newest first. A queued post with no targets left is listed as cancelled.</summary>
    Task<Result<IReadOnlyList<HeldPost>>> ListHeldPostsAsync(Guid tenantId, int limit, CancellationToken ct = default);

    /// <summary>
    /// Every queued post across every tenant, soonest first, without its targets. Startup hydration reads it to arm
    /// one timer per post; nothing a person asks for does.
    /// </summary>
    Task<Result<IReadOnlyList<HeldPost>>> ListQueuedHeldPostsAsync(CancellationToken ct = default);

    /// <summary>
    /// Moves a post from queued to cancelled, and its targets with it, only if it is still queued. A post already claimed
    /// or finished answers conflict, so a timer that fired a moment earlier is never reported as cancelled.
    /// </summary>
    Task<Result<HeldPost>> CancelHeldPostAsync(Guid tenantId, Guid heldPostId, HeldPostAtCommand command, CancellationToken ct = default);

    /// <summary>
    /// Moves a post from queued to processing and stamps the claim time, in one statement, and answers the post with its
    /// targets. Only one caller wins: any other, or a post that is not queued, answers conflict. A timer holds only the id,
    /// so this finds the tenant itself.
    /// </summary>
    Task<Result<HeldPost>> ClaimHeldPostAsync(Guid heldPostId, HeldPostAtCommand command, CancellationToken ct = default);

    /// <summary>Records what became of one target of a claimed post. A target already decided answers conflict and is not changed.</summary>
    Task<Result<HeldPostTarget>> RecordHeldTargetOutcomeAsync(Guid heldPostId, Guid targetId, RecordHeldTargetOutcomeCommand command, CancellationToken ct = default);

    /// <summary>Finishes a claimed post in the state its targets add up to. A post not processing answers conflict.</summary>
    Task<Result<HeldPost>> FinishHeldPostAsync(Guid heldPostId, FinishHeldPostCommand command, CancellationToken ct = default);

    /// <summary>
    /// Fails every post still processing since before <see cref="FailStaleHeldPostsCommand.ClaimedBefore"/>: its targets not yet
    /// decided become outcome_unknown and the post finishes failed. A restart in the middle of a send cannot say whether
    /// the platform got it, so nothing is sent again.
    /// </summary>
    Task<Result<SocialStaleHeldPosts>> FailStaleHeldPostsAsync(FailStaleHeldPostsCommand command, CancellationToken ct = default);

    // Retention and recovery. Each is one call; the caller decides when to make it.

    /// <summary>
    /// Scrubs the text and author name of every event whose retention has run out as of <paramref name="asOf"/>, and
    /// deletes every kept step failure older than <see cref="SocialStepFailures.Retention"/>.
    /// </summary>
    Task<Result<SocialPurgeResult>> PurgeExpiredAsync(DateTime asOf, CancellationToken ct = default);

    /// <summary>
    /// Fails every draft still sending, with <see cref="SocialFailureCodes.OutcomeUnknown"/>, and writes an
    /// audit row for each. A restart in the middle of a send cannot say whether the platform got it, so
    /// the draft is never sent again and the operator checks on the platform.
    /// </summary>
    Task<Result<SocialInterruptedSends>> FailInterruptedSendsAsync(DateTime at, CancellationToken ct = default);
}
