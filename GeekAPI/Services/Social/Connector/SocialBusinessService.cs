using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Connector;

/// <summary>
/// A customer's business login after it is connected: it hands out the business token (renewing it when it is
/// inside its renewal window) and lists the ad accounts, pixels and catalogs that token reaches, storing the
/// list. It is the only component, with <see cref="SocialConnectService"/> at connection time, that decrypts a
/// business token. There is no timer: a token nobody asks for is not renewed, and one that expires meanwhile is
/// found out the next time it is asked for.
/// </summary>
/// <remarks>
/// What each outcome does mirrors <see cref="SocialTokenProvider"/>: past its expiry, or refused by the platform
/// (token_invalid, forbidden), marks the business reconnect_required and fails the request with that code;
/// the platform being down or throttling fails the request and marks nothing, because nothing says the grant is gone.
/// </remarks>
public sealed class SocialBusinessService
{
    private readonly ISocialStore _store;
    private readonly SocialCredentialProtector _protector;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _clock;
    private readonly ILogger<SocialBusinessService> _logger;

    public SocialBusinessService(
        ISocialStore store,
        SocialCredentialProtector protector,
        IServiceProvider services,
        TimeProvider clock,
        ILogger<SocialBusinessService> logger)
    {
        _store = store;
        _protector = protector;
        _services = services;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>A usable token for the business, renewed first when it is inside its renewal window.</summary>
    public async Task<Result<SocialToken>> GetTokenAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct = default)
    {
        var business = await FindAsync(tenantId, businessConnectionId, ct).ConfigureAwait(false);
        return business.IsSuccess
            ? await TokenForAsync(business.Value!, ct).ConfigureAwait(false)
            : Result<SocialToken>.Failure(business.Error!, business.ErrorCode!);
    }

    /// <summary>Lists what the business reaches with its stored token and replaces the stored list with it.</summary>
    public async Task<Result<BusinessAssetSync>> SyncAssetsAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct = default)
    {
        var business = await FindAsync(tenantId, businessConnectionId, ct).ConfigureAwait(false);
        if (!business.IsSuccess)
            return Result<BusinessAssetSync>.Failure(business.Error!, business.ErrorCode!);

        var token = await TokenForAsync(business.Value!, ct).ConfigureAwait(false);
        return token.IsSuccess
            ? await SyncAssetsAsync(business.Value!, token.Value!, ct).ConfigureAwait(false)
            : Result<BusinessAssetSync>.Failure(token.Error!, token.ErrorCode!);
    }

    /// <summary>
    /// Lists what <paramref name="token"/> reaches under <paramref name="business"/> and replaces the stored list.
    /// A refused token marks the business reconnect_required. Nothing is stored when the listing fails.
    /// </summary>
    public async Task<Result<BusinessAssetSync>> SyncAssetsAsync(BusinessConnection business, SocialToken token, CancellationToken ct = default)
    {
        var connector = ConnectorFor(business.Platform);
        if (connector is null)
            return Result<BusinessAssetSync>.Failure(
                $"GeekSocial cannot list a {business.Platform} business's assets yet.", SocialFailureCodes.NotSupported);

        var listed = await connector.ListBusinessAssetsAsync(business.BusinessId, token, ct).ConfigureAwait(false);
        if (!listed.IsSuccess)
        {
            _logger.LogError("Business {BusinessId} ({Platform}) assets could not be listed: {Code}. {Error}",
                business.Id, business.Platform, listed.ErrorCode, listed.Error);
            if (listed.ErrorCode is SocialFailureCodes.TokenInvalid)
            {
                var marked = await RequireReconnectAsync(business, listed.Error!, listed.ErrorCode, ct).ConfigureAwait(false);
                return Result<BusinessAssetSync>.Failure(marked.Error!, marked.ErrorCode!);
            }

            return Result<BusinessAssetSync>.Failure(listed.Error!, listed.ErrorCode ?? SocialFailureCodes.PlatformUnavailable);
        }

        var replaced = await _store.ReplaceBusinessAssetsAsync(business.TenantId, business.Id, new ReplaceBusinessAssetsCommand
        {
            Assets = listed.Value!.Assets,
            ListedAt = _clock.GetUtcNow().UtcDateTime,
        }, ct).ConfigureAwait(false);
        if (!replaced.IsSuccess)
        {
            _logger.LogError("Business {BusinessId} assets could not be stored: {Code}. {Error}", business.Id, replaced.ErrorCode, replaced.Error);
            return Result<BusinessAssetSync>.Failure(replaced.Error!, replaced.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
        }

        foreach (var shortfall in listed.Value.NotGranted)
        {
            _logger.LogWarning("Business {BusinessId}: Meta would not list {Relation} {Kind}: {Code}.",
                business.Id, shortfall.Relation, shortfall.Kind, shortfall.Code);
        }

        return Result<BusinessAssetSync>.Success(new BusinessAssetSync
        {
            BusinessConnectionId = business.Id,
            Assets = replaced.Value!.ToList(),
            NotGranted = listed.Value.NotGranted,
        });
    }

    private async Task<Result<BusinessConnection>> FindAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct)
    {
        var all = await _store.ListBusinessConnectionsAsync(tenantId, ct).ConfigureAwait(false);
        if (!all.IsSuccess)
            return Result<BusinessConnection>.Failure(all.Error!, all.ErrorCode ?? SocialFailureCodes.StoreUnavailable);

        var business = all.Value!.FirstOrDefault(b => b.Id == businessConnectionId);
        return business is null
            ? Result<BusinessConnection>.Failure("No such business.", SocialFailureCodes.NotFound)
            : Result<BusinessConnection>.Success(business);
    }

    private async Task<Result<SocialToken>> TokenForAsync(BusinessConnection business, CancellationToken ct)
    {
        if (business.Status == SocialAccountStatuses.ReconnectRequired)
            return Result<SocialToken>.Failure(
                "The business must be connected again before anything can be read from it.", SocialFailureCodes.TokenInvalid);

        var credential = await _store.GetBusinessCredentialAsync(business.TenantId, business.Id, ct).ConfigureAwait(false);
        if (!credential.IsSuccess)
            return Result<SocialToken>.Failure(credential.Error!, credential.ErrorCode ?? SocialFailureCodes.StoreUnavailable);

        var opened = _protector.Unprotect(credential.Value!.Token);
        if (!opened.IsSuccess)
            return opened;

        var token = opened.Value!;
        var now = _clock.GetUtcNow().UtcDateTime;
        if (token.ExpiresAt is not { } expiresAt)
            return Result<SocialToken>.Success(token);

        if (expiresAt <= now)
            return await RequireReconnectAsync(business, "The business token has expired.", SocialFailureCodes.TokenInvalid, ct).ConfigureAwait(false);

        if (expiresAt - now > SocialTokenProvider.RenewalWindow)
            return Result<SocialToken>.Success(token);

        return await RenewAsync(business, token, now, ct).ConfigureAwait(false);
    }

    private async Task<Result<SocialToken>> RenewAsync(BusinessConnection business, SocialToken token, DateTime now, CancellationToken ct)
    {
        var connector = ConnectorFor(business.Platform);
        if (connector is null)
            return Result<SocialToken>.Failure(
                $"No business connector is registered for {business.Platform}, so its token cannot be renewed.", SocialFailureCodes.NotConfigured);

        var renewed = await connector.RefreshBusinessTokenAsync(token, ct).ConfigureAwait(false);
        if (!renewed.IsSuccess)
        {
            _logger.LogError("Business {BusinessId} token renewal failed: {Code}. {Error}", business.Id, renewed.ErrorCode, renewed.Error);
            var refused = renewed.ErrorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden;

            // Marking the business comes first, because that is what stops a read; the audit follows.
            var outcome = refused
                ? await RequireReconnectAsync(business, renewed.Error!, renewed.ErrorCode!, ct).ConfigureAwait(false)
                : Result<SocialToken>.Failure(renewed.Error!, renewed.ErrorCode ?? SocialFailureCodes.PlatformUnavailable);

            var audited = await AuditAsync(business, ActionOutcomes.Failed, renewed.ErrorCode, now, ct).ConfigureAwait(false);
            return audited.IsSuccess
                ? outcome
                : Result<SocialToken>.Failure(audited.Error!, audited.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
        }

        var sealedToken = _protector.Protect(renewed.Value!);
        if (!sealedToken.IsSuccess)
            return Result<SocialToken>.Failure(sealedToken.Error!, sealedToken.ErrorCode!);

        var stored = await _store.StoreBusinessTokenAsync(business.TenantId, business.Id, new StoreSocialTokenCommand { Token = sealedToken.Value! }, ct).ConfigureAwait(false);
        if (!stored.IsSuccess)
            return Result<SocialToken>.Failure(stored.Error!, stored.ErrorCode ?? SocialFailureCodes.StoreUnavailable);

        var audit = await AuditAsync(business, ActionOutcomes.Succeeded, null, now, ct).ConfigureAwait(false);
        return audit.IsSuccess
            ? Result<SocialToken>.Success(renewed.Value!)
            : Result<SocialToken>.Failure(audit.Error!, audit.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
    }

    private async Task<Result<SocialToken>> RequireReconnectAsync(BusinessConnection business, string reason, string code, CancellationToken ct)
    {
        var marked = await _store.MarkBusinessReconnectRequiredAsync(business.TenantId, business.Id, ct).ConfigureAwait(false);
        if (!marked.IsSuccess)
        {
            // The grant is gone and the store would not say so: the caller must see the store's failure, not a quiet token_invalid.
            _logger.LogError("Business {BusinessId} could not be marked reconnect_required: {Code}.", business.Id, marked.ErrorCode);
            return Result<SocialToken>.Failure(marked.Error!, marked.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
        }

        _logger.LogWarning("Business {BusinessId} ({Platform}) now needs connecting again: {Code}.", business.Id, business.Platform, code);
        return Result<SocialToken>.Failure(reason, code);
    }

    private ISocialBusinessConnector? ConnectorFor(string platform) =>
        SocialPlatforms.IsKnown(platform) ? _services.GetKeyedService<ISocialBusinessConnector>(platform) : null;

    private Task<Result<ActionAudit>> AuditAsync(BusinessConnection business, string outcome, string? failureCode, DateTime at, CancellationToken ct) =>
        _store.RecordAuditAsync(business.TenantId, new ActionAudit
        {
            AccountId = null,
            Platform = business.Platform,
            Action = ActionKinds.RefreshToken,
            Outcome = outcome,
            PlatformObjectId = business.BusinessId,
            FailureCode = outcome == ActionOutcomes.Succeeded ? null : SocialFailureCodes.IsKnown(failureCode) ? failureCode : SocialFailureCodes.PlatformRejected,
            FailureDetail = outcome == ActionOutcomes.Succeeded ? null : "The platform did not renew the business token.",
            OccurredAt = at,
        }, ct);
}
