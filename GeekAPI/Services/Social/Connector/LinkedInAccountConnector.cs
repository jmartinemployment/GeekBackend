using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Connector;

/// <summary>
/// Connects the LinkedIn company Pages a person administers. The person signs in on LinkedIn's own screen
/// (<c>https://www.linkedin.com/oauth/v2/authorization</c>), the code is traded at the token endpoint, and the Pages are
/// read from <c>GET /rest/organizationAcls?q=roleAssignee&amp;role=ADMINISTRATOR&amp;state=APPROVED</c> and named from
/// <c>GET /rest/organizations/{id}</c> (<c>localizedName</c>). Every Page is stored with the one member token, because a
/// LinkedIn token belongs to the person and reaches each Page they administer.
/// </summary>
/// <remarks>
/// Not proven against LinkedIn: no LinkedIn app with Community Management access exists yet. Each step follows LinkedIn's
/// pages as read on 2026-11-29; the first real connect settles what they leave open (which admin scope the access-control
/// finder needs, and whether the role element names its Page as <c>organization</c> or <c>organizationTarget</c>, which
/// the page's own samples disagree on, so both are read).
/// </remarks>
public sealed class LinkedInAccountConnector : ISocialAccountConnector, ISocialWebhookRemover
{
    private const string OrganizationUrnPrefix = "urn:li:organization:";

    /// <summary>Roles asked for per page, and the most pages read before the connect stops and says so.</summary>
    private const int PageSize = 100;
    private const int MostPages = 10;

    private readonly LinkedInOptions _options;
    private readonly LinkedInClient _linkedIn;
    private readonly TimeProvider _clock;

    public LinkedInAccountConnector(LinkedInOptions options, LinkedInClient linkedIn, TimeProvider clock)
    {
        _options = options;
        _linkedIn = linkedIn;
        _clock = clock;
    }

    public string Platform => SocialPlatforms.LinkedInOrganization;

    public Result<Uri> BuildAuthorizationUrl(string state, Uri redirectUri)
    {
        if (_options.Missing() is { } missing)
            return Result<Uri>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(state))
            return Result<Uri>.Failure("A state value is required.", SocialFailureCodes.InvalidRequest);
        if (!redirectUri.IsAbsoluteUri || redirectUri.Scheme != Uri.UriSchemeHttps && !redirectUri.IsLoopback)
            return Result<Uri>.Failure("The redirect address must be an absolute https address.", SocialFailureCodes.InvalidRequest);

        // Scopes are one space-delimited value; EscapeDataString writes each space as %20, as LinkedIn's example does.
        var query = string.Join('&', new[]
        {
            Pair("response_type", "code"),
            Pair("client_id", _options.ClientId!),
            Pair("redirect_uri", redirectUri.ToString()),
            Pair("state", state),
            Pair("scope", string.Join(' ', LinkedInOptions.Scopes)),
        });
        return Result<Uri>.Success(new Uri($"https://www.linkedin.com/oauth/v2/authorization?{query}"));
    }

    public async Task<Result<SocialConnection>> ExchangeAuthorizationCodeAsync(string code, Uri redirectUri, CancellationToken ct = default)
    {
        if (_options.Missing() is { } missing)
            return Result<SocialConnection>.Failure(missing, SocialFailureCodes.NotConfigured);
        if (string.IsNullOrWhiteSpace(code))
            return Result<SocialConnection>.Failure("LinkedIn sent no code.", SocialFailureCodes.InvalidRequest);

        var exchanged = await _linkedIn.TokenAsync(new[]
        {
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new("code", code),
            new("client_id", _options.ClientId!),
            new("client_secret", _options.ClientSecret!),
            new("redirect_uri", redirectUri.ToString()),
        }, ct).ConfigureAwait(false);
        if (!exchanged.IsSuccess)
            return Result<SocialConnection>.Failure($"LinkedIn did not accept the sign-in. {exchanged.Error}", exchanged.ErrorCode!);

        var token = TokenFrom(exchanged.Value);
        if (!token.IsSuccess)
            return Result<SocialConnection>.Failure(token.Error!, token.ErrorCode!);

        // LinkedIn names the granted scopes in the token answer. A login that did not grant one of ours is refused here
        // with the scope named, rather than failing later at the first post.
        if (StringOf(exchanged.Value, "scope") is { } granted)
        {
            var grantedScopes = granted.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var notGranted = LinkedInOptions.Scopes.Where(s => !grantedScopes.Contains(s, StringComparer.Ordinal)).ToList();
            if (notGranted.Count > 0)
                return Result<SocialConnection>.Failure(
                    $"The LinkedIn sign-in did not grant {string.Join(" and ", notGranted)}, so no Page was connected. Connect again and allow it, or check that the LinkedIn app has the Community Management product.",
                    SocialFailureCodes.Forbidden);
        }

        var organizationIds = await AdministeredOrganizationIdsAsync(token.Value!, ct).ConfigureAwait(false);
        if (!organizationIds.IsSuccess)
            return Result<SocialConnection>.Failure(organizationIds.Error!, organizationIds.ErrorCode!);
        if (organizationIds.Value!.Count == 0)
            return Result<SocialConnection>.Failure(
                "LinkedIn lists no company Page that this LinkedIn login administers, so no Page was connected. Sign in as a Page administrator.",
                SocialFailureCodes.Forbidden);

        var connection = new SocialConnection();
        foreach (var organizationId in organizationIds.Value)
        {
            var named = await _linkedIn.GetAsync($"organizations/{Uri.EscapeDataString(organizationId)}", token.Value!, ct).ConfigureAwait(false);
            if (!named.IsSuccess)
            {
                // A Page LinkedIn will not describe to this login is left out and said so; anything else stops the connect.
                if (named.ErrorCode is SocialFailureCodes.Forbidden or SocialFailureCodes.NotFound)
                {
                    connection.Notices.Add($"LinkedIn would not describe company Page {organizationId} to this login ({named.Error}), so it was not connected.");
                    continue;
                }

                return Result<SocialConnection>.Failure($"LinkedIn did not describe company Page {organizationId}. {named.Error}", named.ErrorCode!);
            }

            var name = StringOf(named.Value, "localizedName");
            if (name is null)
                return Result<SocialConnection>.Failure(
                    $"LinkedIn described company Page {organizationId} without its name, so no Page was connected.", SocialFailureCodes.PlatformRejected);

            connection.Accounts.Add(new SocialConnectedAccount
            {
                Platform = SocialPlatforms.LinkedInOrganization,
                PlatformAccountId = organizationId,
                DisplayName = name,
                Token = token.Value!,
            });
        }

        if (connection.Accounts.Count == 0)
            return Result<SocialConnection>.Failure(
                $"LinkedIn would not describe any of this login's company Pages, so none was connected. {string.Join(" ", connection.Notices)}",
                SocialFailureCodes.Forbidden);

        return Result<SocialConnection>.Success(connection);
    }

    /// <summary>
    /// LinkedIn gives a 60-day access token and a refresh token only to apps it has enabled for programmatic refresh, and
    /// GeekSocial does not keep one. The token is used until it expires; then the Page asks to be reconnected.
    /// </summary>
    public Task<Result<SocialToken>> RefreshTokenAsync(SocialToken token, CancellationToken ct = default) =>
        Task.FromResult(Result<SocialToken>.Failure(
            "GeekSocial keeps no LinkedIn refresh token; reconnect the Page before its 60-day token expires.", SocialFailureCodes.NotSupported));

    /// <summary>
    /// Proves the token by asking for one of the person's Page roles. LinkedIn's answer carries no scopes and no expiry, so
    /// the expiry is the one LinkedIn gave at sign-in and no scopes are listed.
    /// </summary>
    public async Task<Result<SocialTokenStatus>> GetTokenStatusAsync(SocialToken token, CancellationToken ct = default)
    {
        var answer = await _linkedIn.GetAsync(AclQuery(count: 1, start: 0), token, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<SocialTokenStatus>.Failure($"LinkedIn did not accept the token. {answer.Error}", answer.ErrorCode!);

        return Result<SocialTokenStatus>.Success(new SocialTokenStatus { IsValid = true, ExpiresAt = token.ExpiresAt });
    }

    /// <summary>
    /// Nothing is subscribed. LinkedIn sends Page events only to apps with Standard access ("Push notifications disabled"
    /// in the Development tier), and its subscription call names the developer application and the member, which this
    /// connector does not hold yet. The answer says so (Active false) instead of pretending events will arrive.
    /// </summary>
    public Task<Result<SocialWebhookSubscription>> EnsureWebhookSubscriptionAsync(
        SocialAccount account, SocialToken token, Uri callbackUrl, CancellationToken ct = default) =>
        Task.FromResult(account.Platform == SocialPlatforms.LinkedInOrganization
            ? Result<SocialWebhookSubscription>.Success(new SocialWebhookSubscription { Active = false, Fields = new List<string>() })
            : Result<SocialWebhookSubscription>.Failure("This connector serves LinkedIn company Pages only.", SocialFailureCodes.InvalidRequest));

    /// <summary>Nothing was ever subscribed (see <see cref="EnsureWebhookSubscriptionAsync"/>), so there is nothing for LinkedIn to stop sending and nothing is sent.</summary>
    public Task<Result<bool>> RemoveWebhookSubscriptionAsync(SocialAccount account, SocialToken token, CancellationToken ct = default) =>
        Task.FromResult(account.Platform == SocialPlatforms.LinkedInOrganization
            ? Result<bool>.Success(false)
            : Result<bool>.Failure("This connector serves LinkedIn company Pages only.", SocialFailureCodes.InvalidRequest));

    private Result<SocialToken> TokenFrom(JsonElement answer)
    {
        var accessToken = StringOf(answer, "access_token");
        if (accessToken is null)
            return Result<SocialToken>.Failure("LinkedIn accepted the sign-in and returned no token.", SocialFailureCodes.PlatformRejected);

        if (!(answer.TryGetProperty("expires_in", out var expiresIn) && expiresIn.ValueKind == JsonValueKind.Number
              && expiresIn.TryGetInt64(out var seconds) && seconds > 0))
            return Result<SocialToken>.Failure("LinkedIn returned a token without saying how long it lasts.", SocialFailureCodes.PlatformRejected);

        return Result<SocialToken>.Success(new SocialToken(accessToken, _clock.GetUtcNow().UtcDateTime.AddSeconds(seconds)));
    }

    /// <summary>The ids of the Pages the person is an approved ADMINISTRATOR of, read page by page with <c>count</c> and <c>start</c>.</summary>
    private async Task<Result<List<string>>> AdministeredOrganizationIdsAsync(SocialToken token, CancellationToken ct)
    {
        var ids = new List<string>();
        for (var page = 0; page < MostPages; page++)
        {
            var answer = await _linkedIn.GetAsync(AclQuery(PageSize, page * PageSize), token, ct).ConfigureAwait(false);
            if (!answer.IsSuccess)
                return Result<List<string>>.Failure($"LinkedIn did not list the Pages this login administers. {answer.Error}", answer.ErrorCode!);

            if (!answer.Value.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
                return Result<List<string>>.Failure("LinkedIn answered the Page list without a list.", SocialFailureCodes.PlatformRejected);

            foreach (var element in elements.EnumerateArray())
            {
                var urn = StringOf(element, "organization") ?? StringOf(element, "organizationTarget");
                if (urn is null || !urn.StartsWith(OrganizationUrnPrefix, StringComparison.Ordinal)
                    || !long.TryParse(urn[OrganizationUrnPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    return Result<List<string>>.Failure("LinkedIn listed a Page role without the Page's id.", SocialFailureCodes.PlatformRejected);

                var id = urn[OrganizationUrnPrefix.Length..];
                if (!ids.Contains(id, StringComparer.Ordinal))
                    ids.Add(id);
            }

            if (elements.GetArrayLength() < PageSize)
                return Result<List<string>>.Success(ids);
        }

        return Result<List<string>>.Failure(
            $"This LinkedIn login administers more than {MostPages * PageSize} company Pages; GeekSocial stopped reading the list, so none was connected.",
            SocialFailureCodes.InvalidRequest);
    }

    private static string AclQuery(int count, int start) =>
        $"organizationAcls?q=roleAssignee&role=ADMINISTRATOR&state=APPROVED&count={count.ToString(CultureInfo.InvariantCulture)}&start={start.ToString(CultureInfo.InvariantCulture)}";

    private static string Pair(string name, string value) => $"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value)}";

    private static string? StringOf(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
