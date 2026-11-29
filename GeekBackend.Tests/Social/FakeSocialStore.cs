using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekBackend.Tests.Social;

/// <summary>
/// A store a test scripts one method at a time. A method a test did not script throws, so a component
/// that reaches for the store in a way the test did not expect fails the test and does not get an
/// empty answer that looks like "nothing there".
/// </summary>
internal sealed class FakeSocialStore : ISocialStore
{
    public Func<Guid, Result<SocialTenant>>? OnGetTenantByOwner { get; set; }
    public Func<Guid, Result<SocialTenant>>? OnGetTenant { get; set; }
    public Func<EngagementEvent, Result<bool>>? OnRecordEvent { get; set; }
    public Func<Guid, Result<EngagementEvent>>? OnGetEvent { get; set; }
    public Func<string, Guid?, int, Result<IReadOnlyList<EngagementEvent>>>? OnListEvents { get; set; }
    public Func<DateTime, Result<SocialPurgeResult>>? OnPurge { get; set; }
    public Func<DateTime, Result<SocialInterruptedSends>>? OnFailInterruptedSends { get; set; }
    public Func<Guid, Result<SocialAccount>>? OnGetAccount { get; set; }
    public Func<Guid, Result<IReadOnlyList<SocialAccount>>>? OnListAccounts { get; set; }
    public Func<Guid, Result<SocialAccountCredential>>? OnGetCredential { get; set; }
    public Func<Guid, StoreSocialTokenCommand, Result<SocialAccount>>? OnStoreToken { get; set; }
    public Func<Guid, Result<SocialAccount>>? OnMarkReconnectRequired { get; set; }
    public Func<ConnectSocialAccountCommand, Result<SocialAccount>>? OnConnectAccount { get; set; }
    public Func<ConnectBusinessCommand, Result<BusinessConnection>>? OnConnectBusiness { get; set; }
    public Func<Guid, ReplaceBusinessAssetsCommand, Result<IReadOnlyList<BusinessAsset>>>? OnReplaceBusinessAssets { get; set; }

    /// <summary>Every business login the store was asked to keep, in order.</summary>
    public List<ConnectBusinessCommand> BusinessConnects { get; } = new();

    /// <summary>Every asset set the store was asked to keep, in order, with the business it was for.</summary>
    public List<(Guid BusinessConnectionId, ReplaceBusinessAssetsCommand Command)> BusinessAssetReplacements { get; } = new();
    public Func<ActionAudit, Result<ActionAudit>>? OnRecordAudit { get; set; }
    public Func<Guid, int, Result<IReadOnlyList<SocialPost>>>? OnListPosts { get; set; }
    public Func<Guid, RecordTriageOutcomeCommand, Result<EngagementEvent>>? OnRecordTriageOutcome { get; set; }
    public Func<CreateReplyDraftCommand, Result<ReplyDraft>>? OnCreateDraft { get; set; }
    public Func<Guid, Result<ReplyDraft>>? OnGetDraft { get; set; }
    public Func<string?, Guid?, int, Result<IReadOnlyList<ReplyDraft>>>? OnListDrafts { get; set; }
    public Func<Guid, EditReplyDraftCommand, Result<ReplyDraft>>? OnEditDraft { get; set; }
    public Func<Guid, TransitionReplyDraftCommand, Result<ReplyDraft>>? OnTransitionDraft { get; set; }
    public Func<Guid?, int, Result<IReadOnlyList<ActionAudit>>>? OnListAudit { get; set; }
    public Func<RecordSocialPostCommand, Result<SocialPost>>? OnRecordPost { get; set; }
    public Func<Guid, UpdateSocialAccountSettingsCommand, Result<SocialAccount>>? OnUpdateSettings { get; set; }

    /// <summary>Every transition asked for, in order, whether or not the script accepted it.</summary>
    public List<(Guid DraftId, TransitionReplyDraftCommand Command)> Transitions { get; } = new();

    /// <summary>Every audit row asked for, in order.</summary>
    public List<ActionAudit> Audits { get; } = new();

    /// <summary>Every store write a test may read back, in the order it was made: "draft", "outcome", "edit", "post" or "from->to".</summary>
    public List<string> Writes { get; } = new();

    public List<EngagementEvent> RecordedEvents { get; } = new();

    /// <summary>Every step failure a component asked the store to keep, in order. Not in <see cref="Writes"/>.</summary>
    public List<RecordSocialStepFailureCommand> StepFailures { get; } = new();

    /// <summary>Answers a keep. Unset, every keep succeeds, so a test scripts it only to make keeping fail.</summary>
    public Func<RecordSocialStepFailureCommand, Result<SocialStepFailure>>? OnRecordStepFailure { get; set; }

    public Func<int, Result<SocialTenantStatus>>? OnGetTenantStatus { get; set; }

    /// <summary>The tenant of every tenant-scoped call, in order, so a test can check which tenant a component asked for.</summary>
    public List<Guid> TenantsSeen { get; } = new();

    private Task<Result<T>> Seen<T>(Guid tenantId, Result<T> answer)
    {
        TenantsSeen.Add(tenantId);
        return Task.FromResult(answer);
    }

    private static T Scripted<T>(T? script, string method) where T : class =>
        script ?? throw new InvalidOperationException($"The test did not script {method}.");

    public Task<Result<bool>> RecordEventAsync(EngagementEvent engagementEvent, CancellationToken ct = default)
    {
        RecordedEvents.Add(engagementEvent);
        return Task.FromResult(Scripted(OnRecordEvent, nameof(RecordEventAsync))(engagementEvent));
    }

    public Task<Result<EngagementEvent>> GetEventAsync(Guid tenantId, Guid eventId, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnGetEvent, nameof(GetEventAsync))(eventId));

    public Task<Result<IReadOnlyList<EngagementEvent>>> ListEventsAsync(Guid tenantId, string triageState, Guid? accountId, int limit, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnListEvents, nameof(ListEventsAsync))(triageState, accountId, limit));

    public Task<Result<SocialPurgeResult>> PurgeExpiredAsync(DateTime asOf, CancellationToken ct = default) =>
        Task.FromResult(Scripted(OnPurge, nameof(PurgeExpiredAsync))(asOf));

    public Task<Result<SocialInterruptedSends>> FailInterruptedSendsAsync(DateTime at, CancellationToken ct = default) =>
        Task.FromResult(Scripted(OnFailInterruptedSends, nameof(FailInterruptedSendsAsync))(at));

    // ----- Held posts: each is scripted by the test that reaches for it; the calls are kept in order. -----

    public Func<HoldPostCommand, Result<HeldPost>>? OnHoldPost { get; set; }
    public Func<int, Result<IReadOnlyList<HeldPost>>>? OnListHeldPosts { get; set; }
    public Func<Result<IReadOnlyList<HeldPost>>>? OnListQueuedHeldPosts { get; set; }
    public Func<Guid, HeldPostAtCommand, Result<HeldPost>>? OnCancelHeldPost { get; set; }
    public Func<Guid, HeldPostAtCommand, Result<HeldPost>>? OnClaimHeldPost { get; set; }
    public Func<Guid, Guid, RecordHeldTargetOutcomeCommand, Result<HeldPostTarget>>? OnRecordHeldTarget { get; set; }
    public Func<Guid, FinishHeldPostCommand, Result<HeldPost>>? OnFinishHeldPost { get; set; }
    public Func<FailStaleHeldPostsCommand, Result<SocialStaleHeldPosts>>? OnFailStaleHeldPosts { get; set; }

    /// <summary>Every held-post store call, in order, as "hold", "list", "queued", "cancel", "claim", "target", "finish" or "stale", with the post id where there is one.</summary>
    public List<string> HeldPostCalls { get; } = new();

    /// <summary>Every target outcome asked for, in order: the post, the target and what was recorded.</summary>
    public List<(Guid HeldPostId, Guid TargetId, RecordHeldTargetOutcomeCommand Command)> HeldTargetOutcomes { get; } = new();

    public Task<Result<HeldPost>> HoldPostAsync(Guid tenantId, HoldPostCommand command, CancellationToken ct = default)
    {
        HeldPostCalls.Add("hold");
        return Seen(tenantId, Scripted(OnHoldPost, nameof(HoldPostAsync))(command));
    }

    public Task<Result<IReadOnlyList<HeldPost>>> ListHeldPostsAsync(Guid tenantId, int limit, CancellationToken ct = default)
    {
        HeldPostCalls.Add("list");
        return Seen(tenantId, Scripted(OnListHeldPosts, nameof(ListHeldPostsAsync))(limit));
    }

    public Task<Result<IReadOnlyList<HeldPost>>> ListQueuedHeldPostsAsync(CancellationToken ct = default)
    {
        HeldPostCalls.Add("queued");
        return Task.FromResult(Scripted(OnListQueuedHeldPosts, nameof(ListQueuedHeldPostsAsync))());
    }

    public Task<Result<HeldPost>> CancelHeldPostAsync(Guid tenantId, Guid heldPostId, HeldPostAtCommand command, CancellationToken ct = default)
    {
        HeldPostCalls.Add($"cancel {heldPostId}");
        return Seen(tenantId, Scripted(OnCancelHeldPost, nameof(CancelHeldPostAsync))(heldPostId, command));
    }

    public Task<Result<HeldPost>> ClaimHeldPostAsync(Guid heldPostId, HeldPostAtCommand command, CancellationToken ct = default)
    {
        HeldPostCalls.Add($"claim {heldPostId}");
        return Task.FromResult(Scripted(OnClaimHeldPost, nameof(ClaimHeldPostAsync))(heldPostId, command));
    }

    public Task<Result<HeldPostTarget>> RecordHeldTargetOutcomeAsync(Guid heldPostId, Guid targetId, RecordHeldTargetOutcomeCommand command, CancellationToken ct = default)
    {
        HeldPostCalls.Add($"target {heldPostId}");
        HeldTargetOutcomes.Add((heldPostId, targetId, command));
        return Task.FromResult(Scripted(OnRecordHeldTarget, nameof(RecordHeldTargetOutcomeAsync))(heldPostId, targetId, command));
    }

    public Task<Result<HeldPost>> FinishHeldPostAsync(Guid heldPostId, FinishHeldPostCommand command, CancellationToken ct = default)
    {
        HeldPostCalls.Add($"finish {heldPostId}");
        return Task.FromResult(Scripted(OnFinishHeldPost, nameof(FinishHeldPostAsync))(heldPostId, command));
    }

    public Task<Result<SocialStaleHeldPosts>> FailStaleHeldPostsAsync(FailStaleHeldPostsCommand command, CancellationToken ct = default)
    {
        HeldPostCalls.Add("stale");
        return Task.FromResult(Scripted(OnFailStaleHeldPosts, nameof(FailStaleHeldPostsAsync))(command));
    }

    public Task<Result<SocialAccount>> GetAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnGetAccount, nameof(GetAccountAsync))(accountId));

    public Task<Result<SocialAccountCredential>> GetCredentialAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnGetCredential, nameof(GetCredentialAsync))(accountId));

    public Task<Result<SocialAccount>> StoreTokenAsync(Guid tenantId, Guid accountId, StoreSocialTokenCommand command, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnStoreToken, nameof(StoreTokenAsync))(accountId, command));

    public Task<Result<SocialAccount>> MarkReconnectRequiredAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnMarkReconnectRequired, nameof(MarkReconnectRequiredAsync))(accountId));

    public Task<Result<SocialAccount>> ConnectAccountAsync(Guid tenantId, ConnectSocialAccountCommand command, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnConnectAccount, nameof(ConnectAccountAsync))(command));

    public Task<Result<ActionAudit>> RecordAuditAsync(Guid tenantId, ActionAudit audit, CancellationToken ct = default)
    {
        Audits.Add(audit);
        return Seen(tenantId, Scripted(OnRecordAudit, nameof(RecordAuditAsync))(audit));
    }

    public Task<Result<IReadOnlyList<SocialAccount>>> ListAccountsAsync(Guid tenantId, CancellationToken ct = default) =>
        OnListAccounts is null ? NotUsed<IReadOnlyList<SocialAccount>>() : Seen(tenantId, OnListAccounts(tenantId));

    public Task<Result<BusinessConnection>> ConnectBusinessAsync(Guid tenantId, ConnectBusinessCommand command, CancellationToken ct = default)
    {
        BusinessConnects.Add(command);
        return Seen(tenantId, Scripted(OnConnectBusiness, nameof(ConnectBusinessAsync))(command));
    }

    public Task<Result<IReadOnlyList<BusinessAsset>>> ReplaceBusinessAssetsAsync(
        Guid tenantId, Guid businessConnectionId, ReplaceBusinessAssetsCommand command, CancellationToken ct = default)
    {
        BusinessAssetReplacements.Add((businessConnectionId, command));
        return Seen(tenantId, Scripted(OnReplaceBusinessAssets, nameof(ReplaceBusinessAssetsAsync))(businessConnectionId, command));
    }

    public Func<Result<IReadOnlyList<BusinessConnection>>>? OnListBusinessConnections { get; set; }
    public Func<Guid, Result<BusinessCredential>>? OnGetBusinessCredential { get; set; }
    public Func<Guid, StoreSocialTokenCommand, Result<BusinessConnection>>? OnStoreBusinessToken { get; set; }
    public Func<Guid, Result<BusinessConnection>>? OnMarkBusinessReconnectRequired { get; set; }

    /// <summary>Every renewed business token the store was asked to keep, in order, with the business it was for.</summary>
    public List<(Guid BusinessConnectionId, StoreSocialTokenCommand Command)> BusinessTokenStores { get; } = new();

    /// <summary>Every business marked reconnect_required, in order.</summary>
    public List<Guid> BusinessReconnects { get; } = new();

    public Task<Result<IReadOnlyList<BusinessConnection>>> ListBusinessConnectionsAsync(Guid tenantId, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnListBusinessConnections, nameof(ListBusinessConnectionsAsync))());

    public Task<Result<IReadOnlyList<BusinessAsset>>> ListBusinessAssetsAsync(Guid tenantId, CancellationToken ct = default) =>
        NotUsed<IReadOnlyList<BusinessAsset>>();

    public Task<Result<BusinessCredential>> GetBusinessCredentialAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnGetBusinessCredential, nameof(GetBusinessCredentialAsync))(businessConnectionId));

    public Task<Result<BusinessConnection>> StoreBusinessTokenAsync(Guid tenantId, Guid businessConnectionId, StoreSocialTokenCommand command, CancellationToken ct = default)
    {
        BusinessTokenStores.Add((businessConnectionId, command));
        return Seen(tenantId, Scripted(OnStoreBusinessToken, nameof(StoreBusinessTokenAsync))(businessConnectionId, command));
    }

    public Task<Result<BusinessConnection>> MarkBusinessReconnectRequiredAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct = default)
    {
        BusinessReconnects.Add(businessConnectionId);
        return Seen(tenantId, Scripted(OnMarkBusinessReconnectRequired, nameof(MarkBusinessReconnectRequiredAsync))(businessConnectionId));
    }

    public Task<Result<SocialAccount>> UpdateSettingsAsync(Guid tenantId, Guid accountId, UpdateSocialAccountSettingsCommand command, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnUpdateSettings, nameof(UpdateSettingsAsync))(accountId, command));
    public Task<Result<SocialPost>> RecordPostAsync(Guid tenantId, RecordSocialPostCommand command, CancellationToken ct = default)
    {
        Writes.Add("post");
        return Seen(tenantId, Scripted(OnRecordPost, nameof(RecordPostAsync))(command));
    }
    public Task<Result<IReadOnlyList<SocialPost>>> ListPostsAsync(Guid tenantId, Guid accountId, int limit, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnListPosts, nameof(ListPostsAsync))(accountId, limit));
    public Task<Result<EngagementEvent>> RecordTriageOutcomeAsync(Guid tenantId, Guid eventId, RecordTriageOutcomeCommand command, CancellationToken ct = default)
    {
        Writes.Add("outcome");
        return Seen(tenantId, Scripted(OnRecordTriageOutcome, nameof(RecordTriageOutcomeAsync))(eventId, command));
    }

    public Task<Result<ReplyDraft>> CreateDraftAsync(Guid tenantId, CreateReplyDraftCommand command, CancellationToken ct = default)
    {
        Writes.Add("draft");
        return Seen(tenantId, Scripted(OnCreateDraft, nameof(CreateDraftAsync))(command));
    }
    public Task<Result<ReplyDraft>> GetDraftAsync(Guid tenantId, Guid draftId, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnGetDraft, nameof(GetDraftAsync))(draftId));
    public Task<Result<IReadOnlyList<ReplyDraft>>> ListDraftsAsync(Guid tenantId, string? status, Guid? accountId, int limit, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnListDrafts, nameof(ListDraftsAsync))(status, accountId, limit));
    public Task<Result<ReplyDraft>> EditDraftAsync(Guid tenantId, Guid draftId, EditReplyDraftCommand command, CancellationToken ct = default)
    {
        Writes.Add("edit");
        return Seen(tenantId, Scripted(OnEditDraft, nameof(EditDraftAsync))(draftId, command));
    }
    public Task<Result<ReplyDraft>> TransitionDraftAsync(Guid tenantId, Guid draftId, TransitionReplyDraftCommand command, CancellationToken ct = default)
    {
        Transitions.Add((draftId, command));
        Writes.Add($"{command.From}->{command.To}");
        return Seen(tenantId, Scripted(OnTransitionDraft, nameof(TransitionDraftAsync))(draftId, command));
    }
    public Task<Result<IReadOnlyList<ActionAudit>>> ListAuditAsync(Guid tenantId, Guid? accountId, int limit, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnListAudit, nameof(ListAuditAsync))(accountId, limit));


    public Task<Result<SocialTenant>> GetTenantByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Task.FromResult(Scripted(OnGetTenantByOwner, nameof(GetTenantByOwnerAsync))(ownerUserId));
    public Task<Result<SocialTenant>> GetTenantAsync(Guid tenantId, CancellationToken ct = default) =>
        Task.FromResult(Scripted(OnGetTenant, nameof(GetTenantAsync))(tenantId));

    public Task<Result<SocialTenant>> CreateTenantAsync(CreateSocialTenantCommand command, CancellationToken ct = default) => throw Unscripted();
    public Task<Result<SocialTenant>> AcceptAiTermsAsync(Guid tenantId, DateTime at, CancellationToken ct = default) => throw Unscripted();

    // The platform reads (no tenant) answer from the script of their tenant-scoped counterpart, so a test scripts one thing.
    public Task<Result<EngagementEvent>> GetEventAcrossTenantsAsync(Guid eventId, CancellationToken ct = default) =>
        Task.FromResult(Scripted(OnGetEvent, nameof(GetEventAcrossTenantsAsync))(eventId));

    public Task<Result<IReadOnlyList<EngagementEvent>>> ListUntriagedEventsAsync(int limit, CancellationToken ct = default) =>
        Task.FromResult(Scripted(OnListEvents, nameof(ListUntriagedEventsAsync))(TriageOutcomes.Untriaged, null, limit));

    public Task<Result<IReadOnlyList<ReplyDraft>>> ListDraftsAcrossTenantsAsync(string status, int limit, CancellationToken ct = default) =>
        Task.FromResult(Scripted(OnListDrafts, nameof(ListDraftsAcrossTenantsAsync))(status, null, limit));

    public Task<Result<SocialStepFailure>> RecordStepFailureAsync(RecordSocialStepFailureCommand command, CancellationToken ct = default)
    {
        StepFailures.Add(command);
        return Task.FromResult(OnRecordStepFailure?.Invoke(command) ?? Result<SocialStepFailure>.Success(new SocialStepFailure
        {
            Id = Guid.NewGuid(),
            TenantId = command.TenantId,
            Step = command.Step,
            Code = command.Code,
            OccurredAt = command.At,
        }));
    }

    public Task<Result<SocialTenantStatus>> GetTenantStatusAsync(Guid tenantId, int failureLimit, CancellationToken ct = default) =>
        Seen(tenantId, Scripted(OnGetTenantStatus, nameof(GetTenantStatusAsync))(failureLimit));

    private static NotSupportedException Unscripted() => new("The component under test should not reach for this store method.");

    private static Task<Result<T>> NotUsed<T>() =>
        throw new InvalidOperationException("This store method is not used by the component under test.");
}
