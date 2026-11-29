using System.Security.Cryptography;
using GeekAPI.Services.Social.Realtime;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.AspNetCore.DataProtection;

namespace GeekAPI.Services.Social.Connector;

/// <summary>What one finished connection stored: the customer's business login when the platform's login is a business login, and each account, Page by Page.</summary>
public sealed class SocialConnectResult
{
    /// <summary>The business login that was stored, or null when the platform's login belongs to a person.</summary>
    public BusinessConnection? Business { get; set; }

    /// <summary>The ad accounts, pixels and catalogs the business reaches and the kinds Meta refused, or null when none was listed.</summary>
    public BusinessAssetSync? BusinessAssets { get; set; }

    /// <summary>Why the business's assets could not be listed. The login is still connected; null when they were listed or there is no business.</summary>
    public string? BusinessAssetsError { get; set; }

    public string? BusinessAssetsErrorCode { get; set; }

    public List<SocialAccount> Accounts { get; set; } = new();
    public List<SocialConnectSubscription> Subscriptions { get; set; } = new();

    /// <summary>What the connect left out and the customer should know, in words (see <see cref="SocialConnection.Notices"/>). Empty when nothing was left out.</summary>
    public List<string> Notices { get; set; } = new();
}

/// <summary>Whether a connected Page's webhook subscription is in place. A failed one carries its reason.</summary>
public sealed class SocialConnectSubscription
{
    public Guid AccountId { get; set; }
    public bool Active { get; set; }
    public string? Code { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// The connect flow a signed-in operator runs from the screen: start (the platform's consent address,
/// with a state only this user can finish within 15 minutes), then complete (trade the code for the
/// accounts, encrypt and store each token, subscribe each account's webhook). Each account stored and
/// each subscription is an audit row. A token never leaves this class except as ciphertext to the store.
/// </summary>
public sealed class SocialConnectService
{
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(15);

    private const string Purpose = "GeekSocial.Connect.State.v1";

    private readonly IServiceProvider _services;
    private readonly ISocialStore _store;
    private readonly SocialCredentialProtector _protector;
    private readonly IDataProtector _state;
    private readonly ISocialRealtime _realtime;
    private readonly SocialBusinessService _business;
    private readonly TimeProvider _clock;
    private readonly ILogger<SocialConnectService> _logger;

    public SocialConnectService(
        IServiceProvider services,
        ISocialStore store,
        SocialCredentialProtector protector,
        IDataProtectionProvider dataProtection,
        ISocialRealtime realtime,
        SocialBusinessService business,
        TimeProvider clock,
        ILogger<SocialConnectService> logger)
    {
        _business = business;
        _services = services;
        _store = store;
        _protector = protector;
        _state = dataProtection.CreateProtector(Purpose);
        _realtime = realtime;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The platform's consent address for <paramref name="userId"/>, returning to <paramref name="redirectUri"/>.</summary>
    public Result<Uri> Start(string platform, string userId, Uri redirectUri)
    {
        var connector = ConnectorFor(platform);
        if (connector is null)
            return Result<Uri>.Failure($"GeekSocial cannot connect a {platform} account yet.", SocialFailureCodes.NotSupported);
        if (string.IsNullOrWhiteSpace(userId))
            return Result<Uri>.Failure("A signed-in user is required.", SocialFailureCodes.Forbidden);

        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var issued = _clock.GetUtcNow().UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var state = _state.Protect($"{platform}\n{userId}\n{redirectUri}\n{issued}\n{nonce}");
        var url = connector.BuildAuthorizationUrl(state, redirectUri);
        if (!url.IsSuccess)
            _logger.LogError("GeekSocial could not start a {Platform} connection: {Code}. {Error}", platform, url.ErrorCode, url.Error);
        return url;
    }

    /// <summary>
    /// Finishes a connection. The state must be one <see cref="Start"/> issued for this user, platform and
    /// redirect address, within its lifetime. Returns every account stored and whether its webhook is in
    /// place; an account whose subscription failed is still connected and the failure is shown with it.
    /// </summary>
    public async Task<Result<SocialConnectResult>> CompleteAsync(
        Guid tenantId, string platform, string userId, string code, string state, Uri redirectUri, Uri webhookUrl, CancellationToken ct)
    {
        var connector = ConnectorFor(platform);
        if (connector is null)
            return Result<SocialConnectResult>.Failure($"GeekSocial cannot connect a {platform} account yet.", SocialFailureCodes.NotSupported);

        string payload;
        try
        {
            payload = _state.Unprotect(state);
        }
        catch (CryptographicException)
        {
            _logger.LogWarning("A {Platform} connection was refused: its state is expired, altered or from before a restart.", platform);
            return Result<SocialConnectResult>.Failure(
                "This connection link has expired or is not valid. Start the connection again.", SocialFailureCodes.InvalidRequest);
        }

        var parts = payload.Split('\n');
        var now = _clock.GetUtcNow().UtcDateTime;
        if (parts.Length != 5
            || !long.TryParse(parts[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var issuedTicks)
            || now - new DateTime(issuedTicks, DateTimeKind.Utc) > StateLifetime
            || new DateTime(issuedTicks, DateTimeKind.Utc) > now + TimeSpan.FromMinutes(1))
        {
            _logger.LogWarning("A {Platform} connection was refused: its state is older than {Minutes} minutes.", platform, StateLifetime.TotalMinutes);
            return Result<SocialConnectResult>.Failure(
                "This connection link has expired. Start the connection again.", SocialFailureCodes.InvalidRequest);
        }

        if (parts[0] != platform || parts[1] != userId || parts[2] != redirectUri.ToString())
        {
            _logger.LogWarning("A {Platform} connection was refused: its state was issued for another user, platform or address.", platform);
            return Result<SocialConnectResult>.Failure(
                "This connection was started by another user or for another address. Start it again.", SocialFailureCodes.Forbidden);
        }

        var exchanged = await connector.ExchangeAuthorizationCodeAsync(code, redirectUri, ct).ConfigureAwait(false);
        if (!exchanged.IsSuccess)
        {
            _logger.LogError("A {Platform} connection failed at the code exchange: {Code}. {Error}", platform, exchanged.ErrorCode, exchanged.Error);
            await AuditAsync(tenantId, null, platform, ActionKinds.Connect, exchanged.ErrorCode, exchanged.Error, null, userId, now, ct).ConfigureAwait(false);
            return Result<SocialConnectResult>.Failure(exchanged.Error!, exchanged.ErrorCode!);
        }

        var result = new SocialConnectResult();
        result.Notices.AddRange(exchanged.Value!.Notices);

        // A business login is stored before any account: its token is what reaches the ad accounts, pixels and
        // catalogs, and a connection that cannot keep it is refused here, never half-kept without it.
        var login = exchanged.Value!;
        if (login.BusinessId is not null)
        {
            if (login.BusinessToken is null)
            {
                _logger.LogError("A {Platform} login named business {BusinessId} and carried no token for it.", platform, login.BusinessId);
                return Result<SocialConnectResult>.Failure(
                    "The login named a business and gave no token for it.", SocialFailureCodes.PlatformRejected);
            }

            var sealedBusiness = _protector.Protect(login.BusinessToken);
            if (!sealedBusiness.IsSuccess)
            {
                _logger.LogError("A {Platform} business token could not be encrypted: {Code}.", platform, sealedBusiness.ErrorCode);
                return Result<SocialConnectResult>.Failure(sealedBusiness.Error!, sealedBusiness.ErrorCode!);
            }

            var business = await _store.ConnectBusinessAsync(tenantId, new ConnectBusinessCommand
            {
                Platform = platform,
                BusinessId = login.BusinessId,
                Token = sealedBusiness.Value!,
                ConnectedAt = now,
            }, ct).ConfigureAwait(false);
            if (!business.IsSuccess)
            {
                _logger.LogError("A connected {Platform} business could not be stored: {Code}. {Error}", platform, business.ErrorCode, business.Error);
                await AuditAsync(tenantId, null, platform, ActionKinds.Connect, business.ErrorCode, business.Error, login.BusinessId, userId, now, ct).ConfigureAwait(false);
                return Result<SocialConnectResult>.Failure(business.Error!, business.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
            }

            result.Business = business.Value;
            await AuditAsync(tenantId, null, platform, ActionKinds.Connect, null, null, login.BusinessId, userId, now, ct).ConfigureAwait(false);

            // The business is connected whether or not its assets can be listed; a listing that fails is
            // shown with the connection and never hidden, and nothing is stored from a partial list.
            var assets = await _business.SyncAssetsAsync(business.Value!, login.BusinessToken, ct).ConfigureAwait(false);
            if (assets.IsSuccess)
            {
                result.BusinessAssets = assets.Value;
            }
            else
            {
                result.BusinessAssetsError = assets.Error;
                result.BusinessAssetsErrorCode = assets.ErrorCode;
            }
        }

        foreach (var granted in login.Accounts)
        {
            var sealedToken = _protector.Protect(granted.Token);
            if (!sealedToken.IsSuccess)
            {
                _logger.LogError("A {Platform} token could not be encrypted: {Code}.", platform, sealedToken.ErrorCode);
                return Result<SocialConnectResult>.Failure(sealedToken.Error!, sealedToken.ErrorCode!);
            }

            var stored = await _store.ConnectAccountAsync(tenantId, new ConnectSocialAccountCommand
            {
                Platform = granted.Platform,
                PlatformAccountId = granted.PlatformAccountId,
                DisplayName = granted.DisplayName,
                Token = sealedToken.Value!,
                ConnectedAt = now,
                PlatformUserId = login.PlatformUserId,
            }, ct).ConfigureAwait(false);
            if (!stored.IsSuccess)
            {
                _logger.LogError("A connected {Platform} account could not be stored: {Code}. {Error}", platform, stored.ErrorCode, stored.Error);
                return Result<SocialConnectResult>.Failure(
                    ConnectStoppedMessage(stored.Error!, granted, result.Accounts.Count, login.Accounts.Count - result.Accounts.Count - 1, result.Business is not null),
                    stored.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
            }

            var account = stored.Value!;
            result.Accounts.Add(account);
            await AuditAsync(tenantId, account.Id, account.Platform, ActionKinds.Connect, null, null, account.PlatformAccountId, userId, now, ct).ConfigureAwait(false);
            await _realtime.AccountChangedAsync(tenantId, account.Id, account.Status, ct).ConfigureAwait(false);

            var subscribed = await connector.EnsureWebhookSubscriptionAsync(account, granted.Token, webhookUrl, ct).ConfigureAwait(false);
            await AuditAsync(tenantId, account.Id, account.Platform, ActionKinds.SubscribeWebhook,
                subscribed.IsSuccess ? null : subscribed.ErrorCode, subscribed.Error, account.PlatformAccountId, userId, now, ct).ConfigureAwait(false);
            if (!subscribed.IsSuccess)
            {
                _logger.LogError("Account {AccountId} is connected and its webhook subscription failed: {Code}. {Error}",
                    account.Id, subscribed.ErrorCode, subscribed.Error);
            }

            result.Subscriptions.Add(new SocialConnectSubscription
            {
                AccountId = account.Id,
                Active = subscribed.IsSuccess && subscribed.Value!.Active,
                Code = subscribed.IsSuccess ? null : subscribed.ErrorCode,
                Error = subscribed.IsSuccess ? null : subscribed.Error,
            });
        }

        _logger.LogInformation("GeekSocial connected {Count} {Platform} account(s).", result.Accounts.Count, platform);
        return Result<SocialConnectResult>.Success(result);
    }

    /// <summary>
    /// What a connect that stopped at a refused account says: the refusal, the account it was refused for, how many
    /// accounts were stored before it and how many after it were never tried, and that the business stays stored. A
    /// refused Page leaves the business behind and the Instagram account that follows it untried, so the person has to
    /// be told both, or the connect reads as having done nothing.
    /// </summary>
    private static string ConnectStoppedMessage(string refusal, SocialConnectedAccount refused, int storedBefore, int notTried, bool businessStored)
    {
        var text = $"{refusal} The {refused.Platform} account \"{refused.DisplayName}\" was not stored; {storedBefore} account(s) were stored before it and {notTried} after it were not tried.";
        return businessStored
            ? $"{text} The business login was stored, so the business is now connected to this customer."
            : text;
    }

    private ISocialAccountConnector? ConnectorFor(string platform) =>
        SocialPlatforms.IsKnown(platform) ? _services.GetKeyedService<ISocialAccountConnector>(platform) : null;

    private async Task AuditAsync(
        Guid tenantId, Guid? accountId, string platform, string action, string? failureCode, string? error,
        string? platformObjectId, string userId, DateTime at, CancellationToken ct)
    {
        var succeeded = failureCode is null && error is null;
        var stored = await _store.RecordAuditAsync(tenantId, new ActionAudit
        {
            AccountId = accountId,
            Platform = platform,
            Action = action,
            Outcome = succeeded ? ActionOutcomes.Succeeded : ActionOutcomes.Failed,
            PlatformObjectId = platformObjectId,
            FailureCode = succeeded ? null : SocialFailureCodes.IsKnown(failureCode) ? failureCode : SocialFailureCodes.PlatformRejected,
            FailureDetail = succeeded ? null : error is { Length: > 500 } ? error[..500] : error,
            ActorUserId = userId,
            OccurredAt = at,
        }, ct).ConfigureAwait(false);

        if (!stored.IsSuccess)
            _logger.LogError("The {Action} audit row for {Platform} could not be stored: {Code}.", action, platform, stored.ErrorCode);
    }
}
