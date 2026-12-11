using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Social;

/// <summary>
/// Deletes an account and everything GeekSocial holds about it, for one tenant. Its own contract, not part of
/// <see cref="ISocialStore"/>, because it is the one operation that deletes rather than records.
/// </summary>
public interface ISocialAccountRemover
{
    /// <summary>
    /// In one transaction: the account's action rows, reply drafts, comments and posts, then the account with its
    /// token. Another tenant's account is not found. Nothing is left behind or kept; a failure leaves everything as it was.
    /// </summary>
    Task<Result<SocialDisconnectCounts>> RemoveAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct = default);

    /// <summary>
    /// Deletes, for every tenant, each account on any of <paramref name="platforms"/> that the platform's person authorized,
    /// with everything held about it, in one transaction. One login can authorize accounts on more than one platform (a Meta
    /// login carries Facebook Pages and Instagram accounts), so the platforms are named together and the request is recorded once.
    /// When <paramref name="confirmationCode"/> is given the request is recorded under it, with how many accounts
    /// were removed and no id of the person. Returns how many accounts were removed; zero is a legitimate answer the caller must surface.
    /// </summary>
    Task<Result<int>> RemoveAccountsOfPlatformUserAsync(
        IReadOnlyList<string> platforms, string platformUserId, string? confirmationCode, DateTime at, CancellationToken ct = default);

    /// <summary>
    /// Overload that folds accounts already removed from <c>geek_publishing</c> into the recorded deletion status row so
    /// <c>meta_deletion_requests</c> reports <c>completed</c> and the combined count when either schema held accounts.
    /// </summary>
    Task<Result<int>> RemoveAccountsOfPlatformUserAsync(
        IReadOnlyList<string> platforms, string platformUserId, string? confirmationCode, DateTime at, int additionalAccountsRemoved, CancellationToken ct = default) =>
        RemoveAccountsOfPlatformUserAsync(platforms, platformUserId, confirmationCode, at, ct);

    /// <summary>One recorded deletion request, or not found for a code that was never issued or has been deleted.</summary>
    Task<Result<SocialDeletionRequest>> GetDeletionRequestAsync(string confirmationCode, CancellationToken ct = default);
}
