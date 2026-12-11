using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Publishing;

/// <summary>
/// Workspace-scoped store for <c>geek_publishing.listening_digests</c> and <c>geek_publishing.content_ideas</c> (migration 0145).
/// </summary>
public interface IListeningIdeasStore
{
    Task<Result<SaveListeningDigestResult>> SaveDigestWithIdeasAsync(
        Guid workspaceId, SaveListeningDigestCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<ContentIdea>>> ListIdeasAsync(
        Guid workspaceId, string? status = null, int limit = 100, CancellationToken ct = default);

    Task<Result<ContentIdea>> GetIdeaAsync(
        Guid workspaceId, Guid ideaId, CancellationToken ct = default);

    Task<Result<IReadOnlyList<ListeningDigest>>> ListDigestsAsync(
        Guid workspaceId, int limit = 10, CancellationToken ct = default);

    Task<Result<ContentIdea>> UpdateIdeaStatusAsync(
        Guid workspaceId, Guid ideaId, UpdateContentIdeaStatusCommand command, CancellationToken ct = default);

    Task<Result<ContentIdea>> MarkIdeaPromotedAsync(
        Guid workspaceId, Guid ideaId, PromoteContentIdeaCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<InboxIntentAggregate>>> GetRecentInboxIntentAggregatesAsync(
        Guid workspaceId, int days = 7, CancellationToken ct = default);

    Task<Result<RecentWorkspaceCopyCorpus>> GetRecentDeduplicationCorpusAsync(
        Guid workspaceId, int days = 30, CancellationToken ct = default);

    Task<Result<IReadOnlyList<ScheduledListeningWorkspace>>> ListWorkspacesForScheduledDigestAsync(
        CancellationToken ct = default);
}
