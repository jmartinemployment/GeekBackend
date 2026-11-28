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

        var deleted = await accounts.RemoveAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        if (!deleted.IsSuccess)
        {
            logger.LogError("Disconnecting account {AccountId} failed in the store ({Code}): {Reason}", accountId, deleted.ErrorCode, deleted.Error);
            return Result<SocialDisconnectOutcome>.Failure(
                $"The account was not deleted: {deleted.Error}{(removed ? " Meta was already told to stop sending events." : string.Empty)}",
                deleted.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
        }

        return Result<SocialDisconnectOutcome>.Success(new SocialDisconnectOutcome
        {
            AccountId = accountId,
            DisplayName = account.Value!.DisplayName,
            Platform = account.Value.Platform,
            SubscriptionRemoved = removed,
            SubscriptionNote = note,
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

        return (true, null);
    }
}
