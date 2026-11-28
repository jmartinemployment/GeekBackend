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
}
