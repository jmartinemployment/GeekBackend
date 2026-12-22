using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Publishing;

/// <summary>
/// Unified <c>geek_publishing</c> social inbox persistence (migration 0142): threads, retention-bounded messages,
/// team assignment, collision locks, single-shot SLA breach tracking, saved replies, and immutable audit events.
/// </summary>
public interface IInboxStore
{
    Task<Result<IReadOnlyList<WebhookAccountTarget>>> FindWebhookAccountsAsync(
        string platform, string platformAccountId, CancellationToken ct = default);

    Task<Result<UpsertInboxMessageResult>> UpsertMessageAsync(
        Guid workspaceId, UpsertInboxMessageCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<InboxThread>>> ListThreadsAsync(
        Guid workspaceId,
        string? status = null,
        string? platform = null,
        Guid? assignedToUserId = null,
        bool slaBreachedOnly = false,
        int limit = 100,
        CancellationToken ct = default,
        string? channelType = null);

    Task<Result<InboxThread>> MarkThreadReadAsync(
        Guid workspaceId, Guid threadId, CancellationToken ct = default) =>
        Task.FromResult(Result<InboxThread>.Failure("Mark read is not supported by this store.", GeekApplication.Models.Workspaces.StoreFailureCodes.NotConfigured));

    Task<Result<InboxThreadDetail>> GetThreadDetailAsync(
        Guid workspaceId, Guid threadId, CancellationToken ct = default);

    Task<Result<InboxThread>> AssignThreadAsync(
        Guid workspaceId, Guid threadId, AssignInboxThreadCommand command, CancellationToken ct = default);

    Task<Result<InboxThread>> UpdateThreadStatusAsync(
        Guid workspaceId, Guid threadId, UpdateInboxThreadStatusCommand command, CancellationToken ct = default);

    Task<Result<InboxThread>> AcquireLockAsync(
        Guid workspaceId, Guid threadId, AcquireInboxLockCommand command, CancellationToken ct = default);

    Task<Result<InboxThread>> ReleaseLockAsync(
        Guid workspaceId, Guid threadId, ReleaseInboxLockCommand command, CancellationToken ct = default);

    Task<Result<InboxThreadDetail>> RecordOutboundReplyAsync(
        Guid workspaceId, Guid threadId, RecordOutboundReplyCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<InboxSlaCandidate>>> ListPendingSlaAsync(CancellationToken ct = default);

    Task<Result<InboxThread>> MarkSlaBreachedAsync(
        Guid threadId, MarkInboxSlaBreachedCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<InboxSavedReply>>> ListSavedRepliesAsync(
        Guid workspaceId, CancellationToken ct = default);

    Task<Result<InboxSavedReply>> CreateSavedReplyAsync(
        Guid workspaceId, SaveInboxSavedReplyCommand command, CancellationToken ct = default);

    Task<Result<InboxSavedReply>> UpdateSavedReplyAsync(
        Guid workspaceId, Guid replyId, SaveInboxSavedReplyCommand command, CancellationToken ct = default);

    Task<Result<bool>> DeleteSavedReplyAsync(
        Guid workspaceId, Guid replyId, CancellationToken ct = default);
}
