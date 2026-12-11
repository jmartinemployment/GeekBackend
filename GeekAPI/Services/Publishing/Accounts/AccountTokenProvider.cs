using System.Collections.Concurrent;
using System.Globalization;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>One lock per account, for this process: a renewal of an account waits for any other renewal of it to finish.</summary>
public sealed class AccountRenewalLocks
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public SemaphoreSlim For(Guid accountId) => _locks.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
}

/// <summary>An account as the sender needs it: its row, and an access token it can use now.</summary>
public sealed record UsableAccount(SocialAccountTokens Account, SocialToken AccessToken);

/// <summary>
/// Hands the sender a usable access token for an account, and is where a stored one is opened for sending. Copied from GeekSocial's
/// <c>SocialTokenProvider</c> and changed where it could not serve:
/// <list type="bullet">
/// <item><b>One renewal at a time per account, within this process.</b> GeekSocial could renew twice at once. A renewal waits for the
/// account's lock, then reads the account again, because the renewal it waited for may already have written new tokens.</item>
/// <item>Renewed tokens are written through <see cref="ISocialAccountStore.RenewAsync"/>, compared against the <c>UpdatedAt</c> they were
/// read at, so two instances never both write. A conflict there is not a refusal: the account is read again, and its new tokens are
/// used when they are good; the account is never marked for it.</item>
/// <item>A token with a refresh token is renewed from it once it is inside its platform's window or past its expiry (a Google access
/// token lasts an hour, so most YouTube sends renew first). A LinkedIn account with no refresh token is never renewed: it is used
/// until its expiry, which the account list shows, and is then marked to be connected again.</item>
/// </list>
/// What each outcome does: no expiry (a Meta Page token) is used as stored; a platform that refuses the renewal (token_invalid or
/// forbidden) marks the account <c>needs_reconnect</c> with the platform's reason, and the request fails with it; a platform that is down,
/// throttling or not set up fails the request without marking the account, because nothing says the grant is gone. A key problem is
/// the operator's to fix and never marks an account. There is no timer: a token nobody asks for is never renewed. A demo connection has
/// no sign-in at all, and asking for one is refused loudly: the sender ends a demo post not sent before it would ever ask, so this is
/// only a second guard.
/// </summary>
public sealed class AccountTokenProvider(
    ISocialAccountStore accounts,
    PublishingTokenProtector protector,
    PlatformConnectors connectors,
    AccountRenewalLocks locks,
    TimeProvider clock,
    ILogger<AccountTokenProvider> logger)
{
    /// <summary>
    /// How long before its expiry an access token is renewed when asked for: within a Google token's hour (YouTube and Google Business
    /// Profile), a week of LinkedIn's 60 days.
    /// </summary>
    public static TimeSpan RenewalWindowFor(string platform) =>
        platform is SocialAccountPlatforms.YouTube or SocialAccountPlatforms.GoogleBusiness ? TimeSpan.FromMinutes(10) : TimeSpan.FromDays(7);

    public async Task<Result<UsableAccount>> GetAsync(Guid accountId, CancellationToken ct)
    {
        var read = await accounts.GetTokensForSenderAsync(accountId, ct).ConfigureAwait(false);
        if (!read.IsSuccess)
            return Result<UsableAccount>.Failure(read.Error!, read.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

        var assessed = await AssessAsync(read.Value!, ct).ConfigureAwait(false);
        if (assessed.Usable is not null || assessed.Failure is not null)
            return Done(assessed);

        var gate = locks.For(accountId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Read again under the lock: the renewal this one waited for may have written new tokens.
            var again = await accounts.GetTokensForSenderAsync(accountId, ct).ConfigureAwait(false);
            if (!again.IsSuccess)
                return Result<UsableAccount>.Failure(again.Error!, again.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

            var reassessed = await AssessAsync(again.Value!, ct).ConfigureAwait(false);
            if (reassessed.Usable is not null || reassessed.Failure is not null)
                return Done(reassessed);

            return await RenewAsync(again.Value!, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        static Result<UsableAccount> Done(Assessment assessment) => assessment.Usable is { } usable
            ? Result<UsableAccount>.Success(usable)
            : assessment.Failure!;
    }

    /// <summary>What an account's stored tokens allow now: used as they are, renewed first, or neither, with why.</summary>
    private sealed record Assessment(UsableAccount? Usable, Result<UsableAccount>? Failure);

    private async Task<Assessment> AssessAsync(SocialAccountTokens account, CancellationToken ct)
    {
        if (account.Demo)
        {
            logger.LogError("A sign-in was asked for demo connection {AccountId}, which has none; nothing is sent through a demo connection.", account.Id);
            return new Assessment(null, Result<UsableAccount>.Failure(
                "This is a demo connection: it has no sign-in, and nothing is ever sent through it.", StoreFailureCodes.Forbidden));
        }

        if (account.Status != SocialAccountStatuses.Connected)
        {
            return new Assessment(null, Result<UsableAccount>.Failure(
                $"The account must be connected again before anything is sent from it. {account.StatusReason}".TrimEnd(), SocialFailureCodes.TokenInvalid));
        }

        if (account.AccessToken is not { } sealedAccess)
        {
            logger.LogError("Account {AccountId} is not a demo connection but holds no access token.", account.Id);
            return new Assessment(null, Result<UsableAccount>.Failure(
                "The account holds no access token, so nothing can be sent from it. Connect it again.", StoreFailureCodes.StoreUnavailable));
        }

        var opened = protector.Open(sealedAccess, TokenOwner.Of(account), account.AccessExpiresAt, account.TokenKeyVersion);
        if (!opened.IsSuccess)
        {
            logger.LogError("Account {AccountId}'s access token could not be opened: {Code}.", account.Id, opened.ErrorCode);
            return new Assessment(null, Result<UsableAccount>.Failure(opened.Error!, opened.ErrorCode!));
        }

        var now = clock.GetUtcNow();
        if (account.AccessExpiresAt is not { } expiresAt || expiresAt - now > RenewalWindowFor(account.Platform))
            return new Assessment(new UsableAccount(account, opened.Value!), null);

        if (account.RefreshToken is null)
        {
            if (expiresAt > now)
                return new Assessment(new UsableAccount(account, opened.Value!), null);

            var marked = await NeedsReconnectAsync(account,
                $"The sign-in expired on {expiresAt.UtcDateTime.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)} and cannot be renewed. Connect the account again.",
                SocialFailureCodes.TokenInvalid, ct).ConfigureAwait(false);
            return new Assessment(null, marked);
        }

        if (account.RefreshExpiresAt is { } refreshExpiresAt && refreshExpiresAt <= now)
        {
            var marked = await NeedsReconnectAsync(account,
                $"The sign-in's renewal expired on {refreshExpiresAt.UtcDateTime.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)}. Connect the account again.",
                SocialFailureCodes.TokenInvalid, ct).ConfigureAwait(false);
            return new Assessment(null, marked);
        }

        return new Assessment(null, null);
    }

    private async Task<Result<UsableAccount>> RenewAsync(SocialAccountTokens account, CancellationToken ct)
    {
        if (connectors.RenewerFor(account.Platform) is not { } renewer)
        {
            return Result<UsableAccount>.Failure(
                $"Geek-Social-v2 has no renewal for {account.Platform}, so the account's token cannot be renewed.", StoreFailureCodes.NotConfigured);
        }

        var owner = TokenOwner.Of(account);
        var refresh = protector.Open(account.RefreshToken, owner, account.RefreshExpiresAt);
        if (!refresh.IsSuccess)
        {
            logger.LogError("Account {AccountId}'s refresh token could not be opened: {Code}.", account.Id, refresh.ErrorCode);
            return Result<UsableAccount>.Failure(refresh.Error!, refresh.ErrorCode!);
        }

        var renewed = await renewer.RenewAsync(refresh.Value!, ct).ConfigureAwait(false);
        if (!renewed.IsSuccess)
        {
            if (renewed.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden)
                return await NeedsReconnectAsync(account, renewed.Error!, renewed.ErrorCode, ct).ConfigureAwait(false);

            logger.LogError("Account {AccountId} ({Platform}) was not renewed: {Code}. {Error}", account.Id, account.Platform, renewed.ErrorCode, renewed.Error);
            return Result<UsableAccount>.Failure(renewed.Error!, renewed.ErrorCode ?? SocialFailureCodes.PlatformUnavailable);
        }

        var access = protector.SealWithVersion(renewed.Value!.AccessToken, owner);
        if (!access.IsSuccess)
            return Result<UsableAccount>.Failure(access.Error!, access.ErrorCode!);

        string? sealedRefresh = null;
        if (renewed.Value.RefreshToken is { } newRefresh)
        {
            var sealedNew = protector.SealWithVersion(newRefresh, owner);
            if (!sealedNew.IsSuccess)
                return Result<UsableAccount>.Failure(sealedNew.Error!, sealedNew.ErrorCode!);
            sealedRefresh = sealedNew.Value!.Ciphertext;
        }

        var stored = await accounts.RenewAsync(account.Id, new RenewSocialAccountCommand(
            account.UpdatedAt,
            access.Value!.Ciphertext,
            sealedRefresh,
            Utc(renewed.Value.AccessToken.ExpiresAt),
            renewed.Value.RefreshToken is null ? null : Utc(renewed.Value.RefreshToken.ExpiresAt),
            access.Value.KeyVersion), ct).ConfigureAwait(false);
        if (stored.IsSuccess)
        {
            logger.LogInformation("Account {AccountId} ({Platform}) was renewed.", account.Id, account.Platform);
            return Result<UsableAccount>.Success(new UsableAccount(stored.Value!, renewed.Value.AccessToken));
        }

        if (stored.ErrorCode != StoreFailureCodes.Conflict)
            return Result<UsableAccount>.Failure(stored.Error!, stored.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

        // The account changed since it was read (connected again, or renewed by another instance). That is not the platform refusing
        // anything, so the account is not marked: its new tokens are used when they are good, and otherwise the request fails saying so.
        logger.LogInformation("Account {AccountId} changed while it was renewed; its tokens are read again.", account.Id);
        var current = await accounts.GetTokensForSenderAsync(account.Id, ct).ConfigureAwait(false);
        if (!current.IsSuccess)
            return Result<UsableAccount>.Failure(current.Error!, current.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

        var reassessed = await AssessAsync(current.Value!, ct).ConfigureAwait(false);
        if (reassessed.Usable is { } usable)
            return Result<UsableAccount>.Success(usable);
        return reassessed.Failure
            ?? Result<UsableAccount>.Failure($"{stored.Error} Its tokens still need renewing; try again.", StoreFailureCodes.Conflict);
    }

    /// <summary>
    /// Marks <paramref name="accountId"/> <c>needs_reconnect</c> when a platform call failed with <c>token_invalid</c>
    /// or a Meta permission refusal (<c>forbidden</c> with Meta code 10 or 200-299). A store failure while marking is
    /// logged as an error and never masks the platform refusal the caller already holds.
    /// </summary>
    public async Task<bool> MarkNeedsReconnectIfAuthRefusedAsync(Guid accountId, string? errorCode, string? error, CancellationToken ct)
    {
        if (!GeekAPI.Services.Social.Meta.MetaGraphClient.IsAuthOrPermissionRefusal(errorCode, error))
            return false;

        var reason = string.IsNullOrWhiteSpace(error)
            ? "The platform refused the account's authorization. Connect the account again."
            : error.Trim();
        var marked = await accounts.MarkNeedsReconnectAsync(accountId, new SocialAccountProblemCommand(reason), ct).ConfigureAwait(false);
        if (!marked.IsSuccess)
        {
            logger.LogError("Account {AccountId} could not be marked to connect again after {Code}: {StoreCode}.", accountId, errorCode, marked.ErrorCode);
            return false;
        }

        logger.LogWarning("Account {AccountId} must be connected again after platform refusal ({Code}).", accountId, errorCode);
        return true;
    }

    private async Task<Result<UsableAccount>> NeedsReconnectAsync(SocialAccountTokens account, string reason, string code, CancellationToken ct)
    {
        var marked = await accounts.MarkNeedsReconnectAsync(account.Id, new SocialAccountProblemCommand(reason), ct).ConfigureAwait(false);
        if (!marked.IsSuccess)
        {
            // The grant is gone and the store would not say so: the caller sees the store's failure, not a quiet token_invalid.
            logger.LogError("Account {AccountId} could not be marked to connect again: {Code}.", account.Id, marked.ErrorCode);
            return Result<UsableAccount>.Failure(marked.Error!, marked.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
        }

        logger.LogWarning("Account {AccountId} ({Platform}) must be connected again: {Code}.", account.Id, account.Platform, code);
        return Result<UsableAccount>.Failure(reason, code);
    }

    private static DateTimeOffset? Utc(DateTime? at) => at is { } value ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)) : null;
}
