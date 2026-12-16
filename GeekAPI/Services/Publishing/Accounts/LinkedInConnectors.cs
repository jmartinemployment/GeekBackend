using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using static GeekAPI.Services.Publishing.Accounts.PlatformAnswers;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// Connects the LinkedIn company Pages a person administers, copied from GeekSocial's <c>LinkedInAccountConnector</c> (its exchange,
/// its Page roles and their names) and changed for Geek-Social-v2: the sign-in is <see cref="LinkedInPagesApp"/>, GeekSocial's app
/// asking for publishing, admin, and comment scopes; each Page is offered, and the person picks which to connect; and LinkedIn's refresh token is
/// kept when LinkedIn returns one, so the Page is renewed rather than reconnected every 60 days.
/// </summary>
/// <remarks>
/// Not proven against LinkedIn, as GeekSocial's is not: which admin scope the access-control finder needs, and whether the role
/// element names its Page as <c>organization</c> or <c>organizationTarget</c> (both are read), are settled by the first real connect.
/// </remarks>
public sealed partial class LinkedInPagesConnector(LinkedInPagesApp app, LinkedInClient linkedIn, TimeProvider clock)
    : IPlatformConnector, IPlatformTokenRenewer
{
    private const string OrganizationUrnPrefix = "urn:li:organization:";

    /// <summary>Roles asked for per page, and the most pages read before the connect stops and says so.</summary>
    private const int PageSize = 100;
    private const int MostPages = 10;

    private readonly LinkedInSignIn _signIn = new(app, linkedIn, clock);

    public string Platform => SocialAccountPlatforms.LinkedInOrganization;

    public bool UsesPkce => false;

    public string? Missing() => app.Missing();

    public Result<Uri> AuthorizationUrl(string state, Uri redirectUri, string? codeChallenge) => _signIn.AuthorizationUrl(state, redirectUri);

    public async Task<Result<ConnectOffers>> ExchangeAsync(string code, Uri redirectUri, string? codeVerifier, CancellationToken ct)
    {
        var grant = await _signIn.ExchangeAsync(code, redirectUri, ct).ConfigureAwait(false);
        if (!grant.IsSuccess)
            return Result<ConnectOffers>.Failure(grant.Error!, grant.ErrorCode!);

        // LinkedIn names the granted scopes in the token answer. A login that did not grant one of ours is refused here with the scope
        // named, rather than failing later at the first post.
        var token = grant.Value!.Token;
        if (grant.Value.Scopes is { } grantedScopes)
        {
            var notGranted = LinkedInPagesApp.Scopes.Where(s => !grantedScopes.Contains(s, StringComparer.Ordinal)).ToList();
            if (notGranted.Count > 0)
            {
                return Result<ConnectOffers>.Failure(
                    $"The LinkedIn sign-in did not grant {string.Join(" and ", notGranted)}, so no Page was connected. Connect again and allow it, or check that the LinkedIn app has the Community Management product.",
                    SocialFailureCodes.Forbidden);
            }
        }

        var roles = await AdministeredOrganizationIdsAsync(token, ct).ConfigureAwait(false);
        if (!roles.IsSuccess)
            return Result<ConnectOffers>.Failure(roles.Error!, roles.ErrorCode!);

        var (organizationIds, skipped) = roles.Value;
        if (organizationIds.Count == 0)
        {
            return Result<ConnectOffers>.Failure(
                $"LinkedIn lists no company Page that this LinkedIn login administers, so no Page was connected. Sign in as a Page administrator. {string.Join(" ", skipped)}".TrimEnd(),
                SocialFailureCodes.Forbidden);
        }

        var offers = new List<ConnectOffer>();
        var notices = new List<string>(skipped);
        foreach (var organizationId in organizationIds)
        {
            var named = await linkedIn.GetAsync($"organizations/{Uri.EscapeDataString(organizationId)}", token, ct).ConfigureAwait(false);
            if (!named.IsSuccess)
            {
                // A Page LinkedIn will not describe to this login is left out and said so; anything else stops the connect.
                if (named.ErrorCode is SocialFailureCodes.Forbidden or SocialFailureCodes.NotFound)
                {
                    notices.Add($"LinkedIn would not describe company Page {organizationId} to this login ({named.Error}), so it was not offered.");
                    continue;
                }

                return Result<ConnectOffers>.Failure($"LinkedIn did not describe company Page {organizationId}. {named.Error}", named.ErrorCode!);
            }

            var name = LinkedInSignIn.StringOf(named.Value, "localizedName");
            if (name is null)
            {
                return Result<ConnectOffers>.Failure(
                    $"LinkedIn described company Page {organizationId} without its name, so no Page was connected.", SocialFailureCodes.PlatformRejected);
            }

            offers.Add(new ConnectOffer(Platform, organizationId, name.Trim(), token, grant.Value.RefreshToken));
        }

        if (offers.Count == 0)
        {
            return Result<ConnectOffers>.Failure(
                $"LinkedIn would not describe any of this login's company Pages, so none was connected. {string.Join(" ", notices)}",
                SocialFailureCodes.Forbidden);
        }

        return Result<ConnectOffers>.Success(new ConnectOffers(offers, notices));
    }

    public Task<Result<RenewedTokens>> RenewAsync(SocialToken refreshToken, CancellationToken ct) =>
        LinkedInRenewal.RenewAsync(app, linkedIn, clock, refreshToken, ct);

    /// <summary>
    /// The ids of the Pages the person is an approved ADMINISTRATOR of, read page by page with <c>count</c> and <c>start</c>. A role on
    /// something that is not a company Page (a brand, for one) is left out, and a sentence names it.
    /// </summary>
    private async Task<Result<(List<string> Ids, List<string> Skipped)>> AdministeredOrganizationIdsAsync(SocialToken token, CancellationToken ct)
    {
        var ids = new List<string>();
        var skipped = new List<string>();
        for (var page = 0; page < MostPages; page++)
        {
            var answer = await linkedIn.GetAsync(AclQuery(PageSize, page * PageSize), token, ct).ConfigureAwait(false);
            if (!answer.IsSuccess)
                return Refused($"LinkedIn did not list the Pages this login administers. {answer.Error}", answer.ErrorCode!);

            if (!answer.Value.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
                return Refused("LinkedIn answered the Page list without a list.", SocialFailureCodes.PlatformRejected);

            foreach (var element in elements.EnumerateArray())
            {
                var urn = LinkedInSignIn.StringOf(element, "organization") ?? LinkedInSignIn.StringOf(element, "organizationTarget");
                if (urn is null)
                    return Refused("LinkedIn listed a Page role without the Page's id.", SocialFailureCodes.PlatformRejected);

                if (!urn.StartsWith(OrganizationUrnPrefix, StringComparison.Ordinal))
                {
                    if (!EntityUrn().IsMatch(urn))
                        return Refused("LinkedIn listed a Page role whose id cannot be read.", SocialFailureCodes.PlatformRejected);
                    skipped.Add($"LinkedIn lists a role on {urn}, which is not a company Page, so it was left out.");
                    continue;
                }

                var id = urn[OrganizationUrnPrefix.Length..];
                if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    return Refused("LinkedIn listed a Page role without the Page's id.", SocialFailureCodes.PlatformRejected);
                if (!ids.Contains(id, StringComparer.Ordinal))
                    ids.Add(id);
            }

            if (elements.GetArrayLength() < PageSize)
                return Result<(List<string>, List<string>)>.Success((ids, skipped));
        }

        return Refused(
            $"This LinkedIn login administers more than {MostPages * PageSize} company Pages; Geek-Social-v2 stopped reading the list, so none was connected.",
            SocialFailureCodes.InvalidRequest);

        static Result<(List<string>, List<string>)> Refused(string error, string code) =>
            Result<(List<string>, List<string>)>.Failure(error, code);
    }

    private static string AclQuery(int count, int start) =>
        $"organizationAcls?q=roleAssignee&role=ADMINISTRATOR&state=APPROVED&count={count.ToString(CultureInfo.InvariantCulture)}&start={start.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>What a LinkedIn URN looks like: fixed words and an id, safe to show.</summary>
    [GeneratedRegex(@"\Aurn:li:[A-Za-z]{1,40}:[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex EntityUrn();
}

/// <summary>
/// Connects the person's own LinkedIn profile, copied from GeekSocial's <c>LinkedInMemberConnector</c> (the exchange and the
/// profile's id and name from <c>GET /v2/userinfo</c>), with <see cref="LinkedInProfileApp"/> as the sign-in and LinkedIn's refresh
/// token kept when LinkedIn returns one. A login offers one profile, so it connects without a choice.
/// </summary>
public sealed class LinkedInProfileConnector(LinkedInProfileApp app, LinkedInClient linkedIn, TimeProvider clock)
    : IPlatformConnector, IPlatformTokenRenewer
{
    private readonly LinkedInSignIn _signIn = new(app, linkedIn, clock);

    public string Platform => SocialAccountPlatforms.LinkedInMember;

    public bool UsesPkce => false;

    public string? Missing() => app.Missing();

    public Result<Uri> AuthorizationUrl(string state, Uri redirectUri, string? codeChallenge) => _signIn.AuthorizationUrl(state, redirectUri);

    public async Task<Result<ConnectOffers>> ExchangeAsync(string code, Uri redirectUri, string? codeVerifier, CancellationToken ct)
    {
        var grant = await _signIn.ExchangeAsync(code, redirectUri, ct).ConfigureAwait(false);
        if (!grant.IsSuccess)
            return Result<ConnectOffers>.Failure(grant.Error!, grant.ErrorCode!);

        if (grant.Value!.Scopes is { } scopes && !scopes.Contains(LinkedInMemberOptions.PostScope, StringComparer.Ordinal))
        {
            return Result<ConnectOffers>.Failure(
                $"The LinkedIn sign-in did not grant {LinkedInMemberOptions.PostScope}, so the profile was not connected. Connect again and allow it, or check that the LinkedIn app has the Share on LinkedIn product.",
                SocialFailureCodes.Forbidden);
        }

        var profile = await linkedIn.UserInfoAsync(grant.Value.Token, ct).ConfigureAwait(false);
        if (!profile.IsSuccess)
            return Result<ConnectOffers>.Failure($"LinkedIn did not say whose profile this is, so nothing was connected. {profile.Error}", profile.ErrorCode!);

        var id = LinkedInSignIn.StringOf(profile.Value, "sub");
        if (id is null || !LinkedInMemberConnector.IsProfileId(id))
            return Result<ConnectOffers>.Failure("LinkedIn described the profile without a usable id, so it was not connected.", SocialFailureCodes.PlatformRejected);

        var name = LinkedInSignIn.StringOf(profile.Value, "name");
        if (name is null)
            return Result<ConnectOffers>.Failure("LinkedIn described the profile without its name, so it was not connected.", SocialFailureCodes.PlatformRejected);

        return Result<ConnectOffers>.Success(new ConnectOffers(
            [new ConnectOffer(Platform, id, name.Trim(), grant.Value.Token, grant.Value.RefreshToken)], []));
    }

    public Task<Result<RenewedTokens>> RenewAsync(SocialToken refreshToken, CancellationToken ct) =>
        LinkedInRenewal.RenewAsync(app, linkedIn, clock, refreshToken, ct);
}

/// <summary>
/// LinkedIn's programmatic refresh: the refresh token traded at the token endpoint (<c>grant_type=refresh_token</c>) for a new access
/// token, and the refresh token LinkedIn answers beside it. LinkedIn answers 400 for a refresh token that is "invalid, expired or
/// revoked", so here a 400 is the grant refused (token_invalid). <c>invalid_client</c> or <c>unauthorized_client</c> is the app's own
/// id or secret, the operator's to fix (not_configured), and never a reason to ask anyone to connect again.
/// </summary>
internal static class LinkedInRenewal
{
    public static async Task<Result<RenewedTokens>> RenewAsync(
        LinkedInApp app, LinkedInClient linkedIn, TimeProvider clock, SocialToken refreshToken, CancellationToken ct)
    {
        if (app.Missing() is { } missing)
            return Result<RenewedTokens>.Failure(missing, SocialFailureCodes.NotConfigured);

        var renewed = await linkedIn.TokenAsync(new[]
        {
            new KeyValuePair<string, string>("grant_type", "refresh_token"),
            new("refresh_token", refreshToken.Reveal()),
            new("client_id", app.ClientId!),
            new("client_secret", app.ClientSecret!),
        }, ct).ConfigureAwait(false);
        if (!renewed.IsSuccess)
        {
            // LinkedInClient names a refusal "LinkedIn refused the call (HTTP n, word)", the word only when it is a plain OAuth word.
            var said = renewed.Error ?? string.Empty;
            var error = $"LinkedIn did not renew the sign-in. {said}";
            if (said.Contains("invalid_client", StringComparison.Ordinal) || said.Contains("unauthorized_client", StringComparison.Ordinal))
                return Result<RenewedTokens>.Failure(error, SocialFailureCodes.NotConfigured);
            return said.Contains("refused the call (HTTP 400", StringComparison.Ordinal)
                ? Result<RenewedTokens>.Failure(error, SocialFailureCodes.TokenInvalid)
                : Result<RenewedTokens>.Failure(error, renewed.ErrorCode!);
        }

        var accessToken = StringOf(renewed.Value, "access_token");
        if (accessToken is null)
            return Result<RenewedTokens>.Failure("LinkedIn renewed the sign-in and returned no token.", SocialFailureCodes.PlatformRejected);
        if (SecondsOf(renewed.Value, "expires_in") is not { } seconds)
            return Result<RenewedTokens>.Failure("LinkedIn returned a token without saying how long it lasts.", SocialFailureCodes.PlatformRejected);

        var now = clock.GetUtcNow().UtcDateTime;
        return Result<RenewedTokens>.Success(new RenewedTokens(
            new SocialToken(accessToken, now.AddSeconds(seconds)), LinkedInSignIn.RefreshTokenOf(renewed.Value, now)));
    }
}
