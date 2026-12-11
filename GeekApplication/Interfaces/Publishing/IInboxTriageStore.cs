using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Publishing;

/// <summary>
/// Persistence for <c>geek_publishing.inbox_triage</c> and <c>geek_publishing.inbox_reply_drafts</c> (migration 0143).
/// </summary>
public interface IInboxTriageStore
{
    /// <summary>
    /// Atomically upserts the triage record for <c>SourceMessageId</c>, replaces its 0..2 grounded reply drafts,
    /// clamps <c>expires_at &lt;= source_message.text_expires_at</c>, and optionally tightens the thread's SLA deadline.
    /// </summary>
    Task<Result<InboxTriageView>> SaveAsync(Guid workspaceId, SaveInboxTriageCommand command, CancellationToken ct = default);

    /// <summary>Returns the latest triage verdict, its 0..2 grounded reply drafts, and resolved cited Brand Brain facts for a thread.</summary>
    Task<Result<InboxTriageView>> GetLatestForThreadAsync(Guid workspaceId, Guid threadId, CancellationToken ct = default);
}
