using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Publishing;

/// <summary>
/// Approval workflow transitions, immutable approval audit log, and inline draft comments.
/// </summary>
public interface IDraftApprovalStore
{
    Task<Result<AgentRunDraft>> TransitionReviewAsync(Guid workspaceId, Guid draftId, TransitionDraftReviewCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<ApprovalEvent>>> ListApprovalEventsAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default);

    Task<Result<IReadOnlyList<DraftComment>>> ListCommentsAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default);

    Task<Result<DraftComment>> AddCommentAsync(Guid workspaceId, Guid draftId, CreateDraftCommentCommand command, CancellationToken ct = default);

    Task<Result<DraftComment>> ResolveCommentAsync(Guid workspaceId, Guid draftId, Guid commentId, ResolveDraftCommentCommand command, CancellationToken ct = default);
}

/// <summary>
/// Scoped external client review magic links (SHA-256 token_hash only; fails closed on expired/revoked/unknown).
/// </summary>
public interface IClientReviewLinkStore
{
    Task<Result<ClientReviewLink>> CreateAsync(Guid workspaceId, CreateClientReviewLinkCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<ClientReviewLink>>> ListAsync(Guid workspaceId, CancellationToken ct = default);

    Task<Result<ClientReviewLink>> RevokeAsync(Guid workspaceId, Guid linkId, CancellationToken ct = default);

    Task<Result<ClientReviewLinkLookup>> GetByTokenHashAsync(string tokenHash, CancellationToken ct = default);
}
