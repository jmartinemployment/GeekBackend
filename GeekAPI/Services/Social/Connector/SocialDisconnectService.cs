using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Connector;

/// <summary>
/// Disconnects one account for its owner: the platform is told to stop sending events, then the account, its token and
/// everything GeekSocial holds about it are deleted. The order matters: the subscription is removed while GeekSocial still
/// holds a token to remove it with. A platform that cannot be told does not stop the deletion, because the data and the
/// token must go whatever the platform does, but it is never hidden: the outcome says the subscription was not removed and why.
/// A deletion that fails is a failure, and the platform has then already been told, so the account shows as needing
/// attention rather than as connected.
/// </summary>
public sealed class SocialDisconnectService(
    ISocialStore store,
    ISocialAccountRemover accounts,
    ISocialTokenProvider tokens,
    IServiceProvider services,
    ILogger<SocialDisconnectService> logger)
{
    public async Task<Result<SocialDisconnectOutcome>> DisconnectAsync(Guid tenantId, Guid accountId, CancellationToken ct)
    {
        var account = await store.GetAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!account.IsSuccess)
            return Result<SocialDisconnectOutcome>.Failure(account.Error ?? "The account could not be loaded.", account.ErrorCode ?? SocialFailureCodes.StoreUnavailable);

        var (removed, note) = await RemoveSubscriptionAsync(account.Value!, ct).ConfigureAwait(false);
        var (revoked, accessNote) = await RevokeAccessAsync(account.Value!, ct).ConfigureAwait(false);

        var deleted = await accounts.RemoveAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!deleted.IsSuccess)
        {
            logger.LogError("Disconnecting account {AccountId} failed in the store ({Code}): {Reason}", accountId, deleted.ErrorCode, deleted.Error);
            var told = removed && note is null ? " The platform was already told to stop sending events." : string.Empty;
            var withdrawn = revoked == true ? " GeekSocial's access was already withdrawn at the platform, so the account must be reconnected to be used again." : string.Empty;
            return Result<SocialDisconnectOutcome>.Failure(
                $"The account was not deleted: {deleted.Error}{told}{withdrawn}",
                deleted.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
        }

        return Result<SocialDisconnectOutcome>.Success(new SocialDisconnectOutcome
        {
            AccountId = accountId,
            DisplayName = account.Value!.DisplayName,
            Platform = account.Value.Platform,
            SubscriptionRemoved = removed,
            SubscriptionNote = note,
            AccessRevoked = revoked,
            AccessNote = accessNote,
            Deleted = deleted.Value!,
        });
    }

    private async Task<(bool Removed, string? Note)> RemoveSubscriptionAsync(SocialAccount account, CancellationToken ct)
    {
        var remover = services.GetKeyedService<ISocialWebhookRemover>(account.Platform);
        if (remover is null)
            return (false, "GeekSocial has no way to stop this platform sending events.");
        if (account.Status != SocialAccountStatuses.Connected)
            return (false, "The account needed reconnecting, so GeekSocial had no working token to stop the platform sending events with.");

        var token = await tokens.GetTokenAsync(account.TenantId, account.Id, ct).ConfigureAwait(false);
        if (!token.IsSuccess)
            return (false, $"GeekSocial could not use the account's token to stop the platform sending events. {token.Error}");

        var result = await remover.RemoveWebhookSubscriptionAsync(account, token.Value!, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            logger.LogWarning("The platform did not confirm removing the webhook for account {AccountId} ({Code}): {Reason}", account.Id, result.ErrorCode, result.Error);
            return (false, result.Error);
        }

        // False: the account was never subscribed, so nothing was sent and nothing will arrive. Said, not claimed as a confirmation.
        return result.Value ? (true, null) : (true, "Nothing was subscribed for this account, so the platform had nothing to stop.");
    }

    /// <summary>
    /// Withdraws GeekSocial's access at the platform, where the platform has a way (YouTube). One Google sign-in is stored
    /// for every channel it owns, so while another connected account of this customer holds the same sign-in, it is kept and
    /// the outcome names that account: withdrawing it would cut that account off too. Null where there is nothing to withdraw.
    /// </summary>
    private async Task<(bool? Revoked, string? Note)> RevokeAccessAsync(SocialAccount account, CancellationToken ct)
    {
        var revoker = services.GetKeyedService<ISocialAccessRevoker>(account.Platform);
        if (revoker is null)
            return (null, null);
        if (account.Status != SocialAccountStatuses.Connected)
            return (false, "The account needed reconnecting, so GeekSocial had no working sign-in to withdraw. Remove GeekSocial in the account's own settings.");

        var token = await tokens.GetTokenAsync(account.TenantId, account.Id, ct).ConfigureAwait(false);
        if (!token.IsSuccess)
            return (false, $"GeekSocial could not use the account's sign-in to withdraw its access. {token.Error}");

        var others = await store.ListAccountsAsync(account.TenantId, ct).ConfigureAwait(false);
        if (!others.IsSuccess)
            return (false, $"GeekSocial could not check whether another account uses the same sign-in, so its access was not withdrawn. {others.Error}");

        var sharing = new List<string>();
        foreach (var other in others.Value!.Where(o => o.Id != account.Id && o.Platform == account.Platform && o.Status == SocialAccountStatuses.Connected))
        {
            var otherToken = await tokens.GetTokenAsync(other.TenantId, other.Id, ct).ConfigureAwait(false);
            if (!otherToken.IsSuccess)
                return (false, $"GeekSocial could not check whether {other.DisplayName} uses the same sign-in, so its access was not withdrawn. {otherToken.Error}");
            if (otherToken.Value!.HasSameValueAs(token.Value!))
                sharing.Add(other.DisplayName);
        }

        if (sharing.Count > 0)
            return (false,
                $"GeekSocial's access was kept because {string.Join(" and ", sharing)} {(sharing.Count == 1 ? "uses" : "use")} the same sign-in. Disconnect {(sharing.Count == 1 ? "it" : "them")} too to withdraw it.");

        var revoked = await revoker.RevokeAccessAsync(token.Value!, ct).ConfigureAwait(false);
        if (!revoked.IsSuccess)
        {
            logger.LogWarning("The platform did not confirm withdrawing access for account {AccountId} ({Code}).", account.Id, revoked.ErrorCode);
            return (false, revoked.Error);
        }

        return (true, null);
    }
}
