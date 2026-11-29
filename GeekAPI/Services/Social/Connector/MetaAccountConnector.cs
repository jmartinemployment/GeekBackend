using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Connector;

/// <summary>
/// The Connector's Facebook Page half: Facebook Login for Business with a configuration that issues a
/// user access token, traded for a long-lived one, from which each Page the owner chose gives a Page
/// token that does not expire (docs/PLATFORM-CAPABILITIES.md 2a). It checks the grant carries every
/// permission the agent needs, and subscribes each Page's <c>feed</c> to the webhook. The app secret
/// and every token travel in a form body or an Authorization header, never in an address, with one
/// exception Meta imposes: <see cref="GetTokenStatusAsync"/>.
/// </summary>
public sealed class MetaAccountConnector : ISocialAccountConnector, ISocialBusinessConnector, ISocialWebhookRemover
{
    /// <summary>
    /// The edges of the customer's business that list what the business token reaches: the kind, whether the
    /// business owns it or is shared it, and the Graph edge (Meta's Business reference).
    /// </summary>
    private static readonly (string Kind, string Relation, string Edge)[] BusinessEdges =
    {
        (BusinessAssetKinds.AdAccount, BusinessAssetRelations.Owned, "owned_ad_accounts"),
        (BusinessAssetKinds.AdAccount, BusinessAssetRelations.Client, "client_ad_accounts"),
        (BusinessAssetKinds.Pixel, BusinessAssetRelations.Owned, "owned_pixels"),
        (BusinessAssetKinds.Pixel, BusinessAssetRelations.Client, "client_pixels"),
        (BusinessAssetKinds.Catalog, BusinessAssetRelations.Owned, "owned_product_catalogs"),
        (BusinessAssetKinds.Catalog, BusinessAssetRelations.Client, "client_product_catalogs"),
    };

    /// <summary>The permissions the login configuration must grant: reading the Pages and their comments, posting, replying and the webhook.</summary>
    public static readonly IReadOnlyList<string> RequiredPermissions = new[]
    {
        "pages_show_list",
        "pages_manage_metadata",
        "pages_read_engagement",
        "pages_read_user_content",
        "pages_manage_posts",
        "pages_manage_engagement",
    };

    /// <summary>
    /// The permissions that let a Page's linked Instagram professional account be read and published to
    /// (docs/PLATFORM-CAPABILITIES.md 2d). They are not required: a login without them still connects its
    /// Pages, and the connection says in words that no Instagram account was connected.
    /// </summary>
    public static readonly IReadOnlyList<string> InstagramPermissions = new[]
    {
        "instagram_basic",
        "instagram_content_publish",
    };

    /// <summary>The webhook field each Page is subscribed to.</summary>
    public const string FeedField = "feed";

    private const int PagesPerRead = 100;
    private const int MaxPageReads = 10;

    private readonly MetaOptions _options;
    private readonly MetaGraphClient _graph;
    private readonly TimeProvider _clock;

    public MetaAccountConnector(MetaOptions options, MetaGraphClient graph, TimeProvider clock)
    {
        _options = options;
        _graph = graph;
        _clock = clock;
    }

    public string Platform => SocialPlatforms.Facebook;

    public Result<Uri> BuildAuthorizationUrl(string state, Uri redirectUri)
    {
        var missing = Missing(includeLoginConfig: true);
        if (missing is not null)
            return Result<Uri>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(state))
            return Result<Uri>.Failure("A state value is required.", SocialFailureCodes.InvalidRequest);
        if (!redirectUri.IsAbsoluteUri || redirectUri.Scheme != Uri.UriSchemeHttps && !redirectUri.IsLoopback)
            return Result<Uri>.Failure("The redirect address must be an absolute https address.", SocialFailureCodes.InvalidRequest);

        var query = string.Join('&', new[]
        {
            Pair("client_id", _options.AppId!),
            Pair("redirect_uri", redirectUri.ToString()),
            Pair("state", state),
            Pair("config_id", _options.LoginConfigId!),
            Pair("response_type", "code"),
            Pair("override_default_response_type", "true"),
        });
        return Result<Uri>.Success(new Uri($"https://www.facebook.com/{MetaOptions.GraphVersion}/dialog/oauth?{query}"));
    }

    public async Task<Result<SocialConnection>> ExchangeAuthorizationCodeAsync(string code, Uri redirectUri, CancellationToken ct = default)
    {
        var missing = Missing(includeLoginConfig: false);
        if (missing is not null)
            return Result<SocialConnection>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(code))
            return Result<SocialConnection>.Failure("The code Meta sent back is missing.", SocialFailureCodes.InvalidRequest);

        // A business login (the configuration's system-user token) is one trade: the code becomes the
        // customer's business token, which is already long-lived. There is no second, longer trade.
        var traded = await _graph.PostAsAppAsync("oauth/access_token", new[]
        {
            new KeyValuePair<string, string>("client_id", _options.AppId!),
            new("client_secret", _options.AppSecret!),
            new("redirect_uri", redirectUri.ToString()),
            new("code", code),
        }, ct).ConfigureAwait(false);
        if (!traded.IsSuccess)
            return Result<SocialConnection>.Failure($"Meta did not accept the login code. {traded.Error}", traded.ErrorCode!);

        var businessTokenText = StringOf(traded.Value, "access_token");
        if (businessTokenText is null)
            return Result<SocialConnection>.Failure("Meta answered the login without a token.", SocialFailureCodes.PlatformRejected);

        DateTime? businessTokenExpiresAt = null;
        if (traded.Value.TryGetProperty("expires_in", out var expiresIn) && expiresIn.ValueKind == JsonValueKind.Number
            && expiresIn.TryGetInt64(out var lifetimeSeconds) && lifetimeSeconds > 0)
            businessTokenExpiresAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(lifetimeSeconds);

        var user = new SocialToken(businessTokenText, businessTokenExpiresAt);
        var granted = await GrantedPermissionsAsync(user, ct).ConfigureAwait(false);
        if (!granted.IsSuccess)
            return Result<SocialConnection>.Failure(granted.Error!, granted.ErrorCode!);

        var lacking = RequiredPermissions.Where(p => !granted.Value!.Contains(p)).ToList();
        if (lacking.Count > 0)
            return Result<SocialConnection>.Failure(
                $"The login did not grant {string.Join(", ", lacking)}. Add them to the Facebook Login for Business configuration and connect again.",
                SocialFailureCodes.Forbidden);

        var businessId = await ClientBusinessIdAsync(user, ct).ConfigureAwait(false);
        if (!businessId.IsSuccess)
            return Result<SocialConnection>.Failure(businessId.Error!, businessId.ErrorCode!);

        var userId = await AuthorizingUserIdAsync(user, ct).ConfigureAwait(false);
        if (!userId.IsSuccess)
            return Result<SocialConnection>.Failure(userId.Error!, userId.ErrorCode!);

        var connection = new SocialConnection
        {
            BusinessId = businessId.Value,
            BusinessToken = user,
            PlatformUserId = userId.Value,
        };

        // Instagram rides on the Page login: each Page can link one Instagram professional account, read with
        // the Page's own token. Without the two permissions no Instagram account is read, and that is said.
        var lackingInstagram = InstagramPermissions.Where(p => !granted.Value!.Contains(p)).ToList();
        var readInstagram = lackingInstagram.Count == 0;
        if (!readInstagram)
            connection.Notices.Add(
                $"No Instagram account was connected: the login did not grant {string.Join(", ", lackingInstagram)}. "
                + "Add them to the Facebook Login for Business configuration and connect again.");

        string? after = null;
        for (var read = 0; read < MaxPageReads; read++)
        {
            var query = new List<KeyValuePair<string, string>>
            {
                new("fields", "id,name,access_token,tasks"),
                new("limit", PagesPerRead.ToString(CultureInfo.InvariantCulture)),
            };
            if (after is not null)
                query.Add(new("after", after));

            var pages = await _graph.GetAsync("me/accounts", user, query, ct).ConfigureAwait(false);
            if (!pages.IsSuccess)
                return Result<SocialConnection>.Failure($"Meta did not list the Pages. {pages.Error}", pages.ErrorCode!);

            if (!pages.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return Result<SocialConnection>.Failure("Meta listed the Pages without a data list.", SocialFailureCodes.PlatformRejected);

            foreach (var page in data.EnumerateArray())
            {
                var id = StringOf(page, "id");
                var name = StringOf(page, "name");
                var pageToken = StringOf(page, "access_token");
                if (id is null || name is null || pageToken is null)
                    return Result<SocialConnection>.Failure(
                        "Meta listed a Page without its id, name or token. Check the person has a task on that Page.", SocialFailureCodes.PlatformRejected);

                // A Page token made from a long-lived user token has no expiry (matrix 2a, Tokens).
                connection.Accounts.Add(new SocialConnectedAccount
                {
                    Platform = SocialPlatforms.Facebook,
                    PlatformAccountId = id,
                    DisplayName = name,
                    Token = new SocialToken(pageToken),
                });

                if (readInstagram)
                {
                    var instagram = await InstagramOfPageAsync(id, name, new SocialToken(pageToken), ct).ConfigureAwait(false);
                    if (instagram.Account is not null)
                        connection.Accounts.Add(instagram.Account);
                    if (instagram.Notice is not null)
                        connection.Notices.Add(instagram.Notice);
                }
            }

            after = pages.Value.TryGetProperty("paging", out var paging)
                && paging.TryGetProperty("next", out _)
                && paging.TryGetProperty("cursors", out var cursors)
                    ? StringOf(cursors, "after")
                    : null;
            if (after is null)
                break;
            if (read == MaxPageReads - 1)
                return Result<SocialConnection>.Failure(
                    $"The login granted more than {PagesPerRead * MaxPageReads} Pages. Choose fewer on the consent screen.", SocialFailureCodes.InvalidRequest);
        }

        if (connection.Accounts.Count == 0)
            return Result<SocialConnection>.Failure(
                "The login granted no Page. Choose at least one Page on Meta's consent screen.", SocialFailureCodes.InvalidRequest);

        return Result<SocialConnection>.Success(connection);
    }

    /// <summary>
    /// The Instagram professional account a Page links, read with the Page's token: <c>GET /{page-id}?fields=instagram_business_account</c>.
    /// A Page with no linked account, a read Meta refuses, or an answer without the account's id gives no account and
    /// a notice in words, so the customer sees which Page's Instagram was left out and why; the Page itself is still
    /// connected. A Page that links no account is never silent: it is the cause of an Instagram account missing from
    /// the Accounts page that is otherwise indistinguishable from a connect that did not run. The account is kept
    /// with the Page's token, which is what publishing to it uses.
    /// </summary>
    private async Task<(SocialConnectedAccount? Account, string? Notice)> InstagramOfPageAsync(
        string pageId, string pageName, SocialToken pageToken, CancellationToken ct)
    {
        var answer = await _graph.GetAsync(Uri.EscapeDataString(pageId), pageToken,
            new[] { new KeyValuePair<string, string>("fields", "instagram_business_account{id,username}") }, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return (null, $"The Instagram account linked to the Page {pageName} could not be read, so it was not connected. {answer.Error}");

        if (!answer.Value.TryGetProperty("instagram_business_account", out var linked) || linked.ValueKind != JsonValueKind.Object)
            return (null, $"The Page {pageName} has no linked Instagram professional account, so no Instagram account was connected for it. "
                + "Link the account to the Page in Meta, then connect again.");

        var instagramId = StringOf(linked, "id");
        if (instagramId is null)
            return (null, $"Meta listed the Instagram account linked to the Page {pageName} without its id, so it was not connected.");

        return (new SocialConnectedAccount
        {
            Platform = SocialPlatforms.Instagram,
            PlatformAccountId = instagramId,
            DisplayName = StringOf(linked, "username") ?? $"Instagram account of {pageName}",
            Token = pageToken,
        }, null);
    }

    /// <summary>
    /// The customer's business portfolio id, read from the business token with <c>me?fields=client_business_id</c>
    /// (Meta's Login for Business documentation). A token that answers without it is refused: the ad
    /// accounts, pixels and catalogs cannot be listed without it.
    /// </summary>
    private async Task<Result<string>> ClientBusinessIdAsync(SocialToken business, CancellationToken ct)
    {
        var answer = await _graph.GetAsync("me", business,
            new[] { new KeyValuePair<string, string>("fields", "client_business_id") }, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<string>.Failure($"Meta did not give the business the login belongs to. {answer.Error}", answer.ErrorCode!);

        var id = StringOf(answer.Value, "client_business_id");
        return id is null
            ? Result<string>.Failure("Meta answered the login without a business id.", SocialFailureCodes.PlatformRejected)
            : Result<string>.Success(id);
    }

    /// <summary>The permissions the login holds now, read with the token in the Authorization header.</summary>
    private async Task<Result<HashSet<string>>> GrantedPermissionsAsync(SocialToken user, CancellationToken ct)
    {
        var answer = await _graph.GetAsync("me/permissions", user, Array.Empty<KeyValuePair<string, string>>(), ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<HashSet<string>>.Failure($"Meta did not list the login's permissions. {answer.Error}", answer.ErrorCode!);

        if (!answer.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return Result<HashSet<string>>.Failure("Meta listed the permissions without a data list.", SocialFailureCodes.PlatformRejected);

        var granted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            if (StringOf(item, "status") == "granted" && StringOf(item, "permission") is { } permission)
                granted.Add(permission);
        }

        return Result<HashSet<string>>.Success(granted);
    }

    /// <summary>
    /// Renews the business token with Meta's documented refresh for an expiring system-user token: the token
    /// is traded at <c>oauth/access_token</c> for a new one that lasts 60 days from now, and the old one keeps
    /// working until its own expiry. Meta's page documents the call as a GET; it is sent as a form POST here, as
    /// the code trade is, so the app secret and the token stay out of the address. Meta does not say that a token
    /// made by the login (rather than by the Business Settings page) can be renewed this way: if it refuses, the
    /// refusal is returned as it is and the customer connects again.
    /// </summary>
    public async Task<Result<SocialToken>> RefreshBusinessTokenAsync(SocialToken token, CancellationToken ct = default)
    {
        var missing = Missing(includeLoginConfig: false);
        if (missing is not null)
            return Result<SocialToken>.Failure(missing, SocialFailureCodes.NotConfigured);

        var renewed = await _graph.PostAsAppAsync("oauth/access_token", new[]
        {
            new KeyValuePair<string, string>("grant_type", "fb_exchange_token"),
            new("client_id", _options.AppId!),
            new("client_secret", _options.AppSecret!),
            new("fb_exchange_token", token.Reveal()),
            new("set_token_expires_in_60_days", "true"),
        }, ct).ConfigureAwait(false);
        if (!renewed.IsSuccess)
            return Result<SocialToken>.Failure($"Meta did not renew the business token. {renewed.Error}", renewed.ErrorCode!);

        var text = StringOf(renewed.Value, "access_token");
        if (text is null)
            return Result<SocialToken>.Failure("Meta renewed the business token without giving one.", SocialFailureCodes.PlatformRejected);

        if (!(renewed.Value.TryGetProperty("expires_in", out var expiresIn) && expiresIn.ValueKind == JsonValueKind.Number
            && expiresIn.TryGetInt64(out var seconds) && seconds > 0))
            return Result<SocialToken>.Failure(
                "Meta renewed the business token without saying when it expires.", SocialFailureCodes.PlatformRejected);

        return Result<SocialToken>.Success(new SocialToken(text, _clock.GetUtcNow().UtcDateTime.AddSeconds(seconds)));
    }

    /// <summary>
    /// Lists the ad accounts, pixels and catalogs the business token reaches, from the six Business edges.
    /// An edge Meta refuses for a missing permission or share (<see cref="SocialFailureCodes.Forbidden"/>) is
    /// reported as not granted; every other failure stops the listing, so what is stored is never half a list.
    /// </summary>
    public async Task<Result<BusinessAssetListing>> ListBusinessAssetsAsync(string businessId, SocialToken token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(businessId))
            return Result<BusinessAssetListing>.Failure("A business id is required.", SocialFailureCodes.InvalidRequest);

        var listing = new BusinessAssetListing();
        var seen = new HashSet<(string Kind, string Id)>();
        foreach (var (kind, relation, edge) in BusinessEdges)
        {
            string? after = null;
            for (var read = 0; read < MaxPageReads; read++)
            {
                var query = new List<KeyValuePair<string, string>>
                {
                    new("fields", "id,name"),
                    new("limit", PagesPerRead.ToString(CultureInfo.InvariantCulture)),
                };
                if (after is not null)
                    query.Add(new("after", after));

                var answer = await _graph.GetAsync($"{Uri.EscapeDataString(businessId)}/{edge}", token, query, ct).ConfigureAwait(false);
                if (!answer.IsSuccess)
                {
                    // Meta answered error 100 to these two edges at every connect on 2026-11-29, which also stopped the
                    // pixels and catalogs from being stored. In Meta's Graph API Explorer the same edge, read with a user
                    // token that lacked ads_read and ads_management, answered error 200: "Ad account owner has NOT grant
                    // ads_management or ads_read permission". So the edge can be read and needs an ads permission. (Meta's
                    // reference pages for the Business node and this edge say reading is not offered; Meta's own answer
                    // contradicts them.) Why GeekAPI's token got 100 and not 200 is not established. Until it is, a
                    // refusal of these two edges is reported as a shortfall with Meta's code and trace id, so the pixels
                    // and catalogs are still stored. It is never silent: the shortfall is returned to the caller and
                    // logged. Any other edge that Meta rejects still stops the listing.
                    var adAccountEdgeRejected = kind == BusinessAssetKinds.AdAccount
                        && answer.ErrorCode == SocialFailureCodes.PlatformRejected;
                    if (answer.ErrorCode == SocialFailureCodes.Forbidden || adAccountEdgeRejected)
                    {
                        listing.NotGranted.Add(new BusinessAssetShortfall
                        {
                            Kind = kind, Relation = relation, Code = answer.ErrorCode!, Error = answer.Error!,
                        });
                        break;
                    }

                    return Result<BusinessAssetListing>.Failure($"Meta did not list the business's {edge}. {answer.Error}", answer.ErrorCode!);
                }

                if (!answer.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    return Result<BusinessAssetListing>.Failure($"Meta listed {edge} without a data list.", SocialFailureCodes.PlatformRejected);

                foreach (var item in data.EnumerateArray())
                {
                    var id = StringOf(item, "id");
                    var name = StringOf(item, "name");
                    if (id is null || name is null)
                        return Result<BusinessAssetListing>.Failure(
                            $"Meta listed an entry of {edge} without its id or name.", SocialFailureCodes.PlatformRejected);

                    // An asset the business owns can also be listed as shared; it is kept once, as the first listing says.
                    if (seen.Add((kind, id)))
                        listing.Assets.Add(new BusinessAssetEntry { Kind = kind, PlatformAssetId = id, DisplayName = name, Relation = relation });
                }

                after = answer.Value.TryGetProperty("paging", out var paging)
                    && paging.TryGetProperty("next", out _)
                    && paging.TryGetProperty("cursors", out var cursors)
                        ? StringOf(cursors, "after")
                        : null;
                if (after is null)
                    break;
                if (read == MaxPageReads - 1)
                    return Result<BusinessAssetListing>.Failure(
                        $"The business lists more than {PagesPerRead * MaxPageReads} entries in {edge}.", SocialFailureCodes.InvalidRequest);
            }
        }

        return Result<BusinessAssetListing>.Success(listing);
    }

    /// <summary>A Page token made from a long-lived user token has no expiry and no renewal; there is nothing to renew.</summary>
    public Task<Result<SocialToken>> RefreshTokenAsync(SocialToken token, CancellationToken ct = default) =>
        Task.FromResult(Result<SocialToken>.Failure(
            "A Facebook Page token does not expire and has no renewal; reconnect the Page if Meta refuses it.", SocialFailureCodes.NotSupported));

    /// <summary>
    /// Meta's <c>debug_token</c>. It is the one call that takes the token being checked in the address,
    /// because Meta accepts it nowhere else; <see cref="MetaGraphClient"/> keeps no request log, so the
    /// address is never written down. The connect flow does not use it: it reads <c>me/permissions</c>.
    /// </summary>
    public async Task<Result<SocialTokenStatus>> GetTokenStatusAsync(SocialToken token, CancellationToken ct = default)
    {
        var missing = Missing(includeLoginConfig: false);
        if (missing is not null)
            return Result<SocialTokenStatus>.Failure(missing, SocialFailureCodes.NotConfigured);

        var answer = await _graph.GetWithAppTokenAsync(
            "debug_token",
            $"{_options.AppId}|{_options.AppSecret}",
            new[] { new KeyValuePair<string, string>("input_token", token.Reveal()) },
            ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<SocialTokenStatus>.Failure($"Meta did not check the token. {answer.Error}", answer.ErrorCode!);

        if (!answer.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return Result<SocialTokenStatus>.Failure("Meta checked the token without saying anything about it.", SocialFailureCodes.PlatformRejected);

        var valid = data.TryGetProperty("is_valid", out var isValid) && isValid.ValueKind == JsonValueKind.True;
        if (!valid)
            return Result<SocialTokenStatus>.Failure("Meta says the token is not valid.", SocialFailureCodes.TokenInvalid);

        if (StringOf(data, "app_id") is { } appId && appId != _options.AppId)
            return Result<SocialTokenStatus>.Failure("The token belongs to another Meta app.", SocialFailureCodes.Forbidden);

        DateTime? expiresAt = null;
        if (data.TryGetProperty("expires_at", out var expires) && expires.ValueKind == JsonValueKind.Number
            && expires.TryGetInt64(out var seconds) && seconds > 0)
            expiresAt = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;

        var scopes = new List<string>();
        if (data.TryGetProperty("scopes", out var granted) && granted.ValueKind == JsonValueKind.Array)
            scopes.AddRange(granted.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!));

        if (expiresAt is { } at && at <= _clock.GetUtcNow().UtcDateTime)
            return Result<SocialTokenStatus>.Failure("The token has expired.", SocialFailureCodes.TokenInvalid);

        return Result<SocialTokenStatus>.Success(new SocialTokenStatus { IsValid = true, ExpiresAt = expiresAt, GrantedScopes = scopes });
    }

    public async Task<Result<SocialWebhookSubscription>> EnsureWebhookSubscriptionAsync(
        SocialAccount account, SocialToken token, Uri callbackUrl, CancellationToken ct = default)
    {
        // An Instagram account is not subscribed to any event yet: GeekSocial reads Page notifications only, and
        // Meta sends Instagram's under a different object that GeekAPI refuses. The answer says so (Active false,
        // no fields) instead of subscribing to something that would only be refused and retried.
        if (account.Platform == SocialPlatforms.Instagram)
            return Result<SocialWebhookSubscription>.Success(new SocialWebhookSubscription { Active = false, Fields = new List<string>() });

        if (account.Platform != SocialPlatforms.Facebook)
            return Result<SocialWebhookSubscription>.Failure("This connector serves Facebook Pages and Instagram accounts only.", SocialFailureCodes.InvalidRequest);

        // The callback address itself is set once in the Meta app's dashboard, with the verify token;
        // a Page subscription names only the fields. callbackUrl is checked so a wrong deployment is seen.
        if (!callbackUrl.IsAbsoluteUri || callbackUrl.Scheme != Uri.UriSchemeHttps)
            return Result<SocialWebhookSubscription>.Failure("The webhook address must be an absolute https address.", SocialFailureCodes.InvalidRequest);

        var path = $"{Uri.EscapeDataString(account.PlatformAccountId)}/subscribed_apps";
        var subscribed = await _graph.PostFormAsync(path, token,
            new[] { new KeyValuePair<string, string>("subscribed_fields", FeedField) }, ct).ConfigureAwait(false);
        if (!subscribed.IsSuccess)
            return Result<SocialWebhookSubscription>.Failure($"Meta did not subscribe the Page. {subscribed.Error}", subscribed.ErrorCode!);
        if (!(subscribed.Value.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True))
            return Result<SocialWebhookSubscription>.Failure("Meta answered the subscription without confirming it.", SocialFailureCodes.PlatformRejected);

        // Read it back: success means Meta took the request, the listing says what it holds.
        var listed = await _graph.GetAsync(path, token, Array.Empty<KeyValuePair<string, string>>(), ct).ConfigureAwait(false);
        if (!listed.IsSuccess)
            return Result<SocialWebhookSubscription>.Failure($"Meta did not list the Page's subscriptions. {listed.Error}", listed.ErrorCode!);

        var fields = new List<string>();
        if (listed.Value.TryGetProperty("data", out var apps) && apps.ValueKind == JsonValueKind.Array)
        {
            foreach (var app in apps.EnumerateArray())
            {
                if (StringOf(app, "id") != _options.AppId)
                    continue;
                if (app.TryGetProperty("subscribed_fields", out var list) && list.ValueKind == JsonValueKind.Array)
                    fields.AddRange(list.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()!));
            }
        }

        if (!fields.Contains(FeedField))
            return Result<SocialWebhookSubscription>.Failure(
                "Meta confirmed the subscription and does not list the feed field for this app.", SocialFailureCodes.PlatformRejected);

        return Result<SocialWebhookSubscription>.Success(new SocialWebhookSubscription { Active = true, Fields = fields });
    }

    public async Task<Result<bool>> RemoveWebhookSubscriptionAsync(SocialAccount account, SocialToken token, CancellationToken ct = default)
    {
        // An Instagram account was never subscribed to an event (see EnsureWebhookSubscriptionAsync), so Meta has
        // nothing to stop sending for it, and nothing is sent.
        if (account.Platform == SocialPlatforms.Instagram)
            return Result<bool>.Success(false);

        if (account.Platform != SocialPlatforms.Facebook)
            return Result<bool>.Failure("This connector serves Facebook Pages and Instagram accounts only.", SocialFailureCodes.InvalidRequest);

        var removed = await _graph.DeleteAsync($"{Uri.EscapeDataString(account.PlatformAccountId)}/subscribed_apps", token, ct).ConfigureAwait(false);
        if (!removed.IsSuccess)
            return Result<bool>.Failure($"Meta did not remove the Page's subscription. {removed.Error}", removed.ErrorCode!);
        if (!(removed.Value.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True))
            return Result<bool>.Failure("Meta answered without confirming the subscription was removed.", SocialFailureCodes.PlatformRejected);

        return Result<bool>.Success(true);
    }

    /// <summary>
    /// The app-scoped id of the person who authorized the login, from Meta's <c>debug_token</c>, which is the id Meta's
    /// deauthorize and data-deletion callbacks name. Null when Meta's answer has no <c>user_id</c>; the callback then
    /// cannot find this connection and records that, so it is seen.
    /// </summary>
    private async Task<Result<string?>> AuthorizingUserIdAsync(SocialToken token, CancellationToken ct)
    {
        var answer = await _graph.GetWithAppTokenAsync(
            "debug_token",
            $"{_options.AppId}|{_options.AppSecret}",
            new[] { new KeyValuePair<string, string>("input_token", token.Reveal()) },
            ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<string?>.Failure($"Meta did not say who authorized the login. {answer.Error}", answer.ErrorCode!);
        if (!answer.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return Result<string?>.Failure("Meta answered the login check without saying anything about it.", SocialFailureCodes.PlatformRejected);

        return Result<string?>.Success(StringOf(data, "user_id"));
    }

    private string? Missing(bool includeLoginConfig)
    {
        var names = new List<string>();
        if (_options.AppId is null) names.Add(MetaOptions.AppIdVariable);
        if (_options.AppSecret is null) names.Add(MetaOptions.AppSecretVariable);
        if (includeLoginConfig && _options.LoginConfigId is null) names.Add(MetaOptions.LoginConfigIdVariable);
        return names.Count == 0 ? null : $"{string.Join(", ", names)} {(names.Count == 1 ? "is" : "are")} not set on GeekAPI, so a Page cannot be connected.";
    }

    private static string Pair(string key, string value) => $"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";

    private static string? StringOf(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
