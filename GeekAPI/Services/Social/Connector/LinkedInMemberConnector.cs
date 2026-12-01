using System.Text.RegularExpressions;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Connector;

/// <summary>
/// Connects the person's own LinkedIn profile. The person signs in on LinkedIn's own screen (<see cref="LinkedInSignIn"/>)
/// and the profile's id and name are read from <c>GET /v2/userinfo</c> (Sign In with LinkedIn using OpenID Connect:
/// <c>sub</c> and <c>name</c>). A profile is posted to and nothing else: LinkedIn gives no one permission to read a
/// profile's comments (<c>r_member_social</c> is closed to new apps).
/// </summary>
/// <remarks>
/// Not proven against LinkedIn until the first real connect. That <c>sub</c> is the id a post's author is written with
/// (<c>urn:li:person:{sub}</c>) is LinkedIn's own instruction: its Share on LinkedIn page says to "see Sign In with LinkedIn
/// using OpenID Connect to see how to retrieve the Person URN".
/// </remarks>
public sealed partial class LinkedInMemberConnector : ISocialAccountConnector, ISocialWebhookRemover
{
    private readonly LinkedInSignIn _signIn;
    private readonly LinkedInClient _linkedIn;

    public LinkedInMemberConnector(LinkedInMemberOptions options, LinkedInClient linkedIn, TimeProvider clock)
    {
        _signIn = new LinkedInSignIn(options, linkedIn, clock);
        _linkedIn = linkedIn;
    }

    public string Platform => SocialPlatforms.LinkedInMember;

    public Result<Uri> BuildAuthorizationUrl(string state, Uri redirectUri) => _signIn.AuthorizationUrl(state, redirectUri);

    public async Task<Result<SocialConnection>> ExchangeAuthorizationCodeAsync(string code, Uri redirectUri, CancellationToken ct = default)
    {
        var grant = await _signIn.ExchangeAsync(code, redirectUri, ct).ConfigureAwait(false);
        if (!grant.IsSuccess)
            return Result<SocialConnection>.Failure(grant.Error!, grant.ErrorCode!);

        if (grant.Value!.Scopes is { } scopes && !scopes.Contains(LinkedInMemberOptions.PostScope, StringComparer.Ordinal))
            return Result<SocialConnection>.Failure(
                $"The LinkedIn sign-in did not grant {LinkedInMemberOptions.PostScope}, so the profile was not connected. Connect again and allow it, or check that the LinkedIn app has the Share on LinkedIn product.",
                SocialFailureCodes.Forbidden);

        var profile = await _linkedIn.UserInfoAsync(grant.Value.Token, ct).ConfigureAwait(false);
        if (!profile.IsSuccess)
            return Result<SocialConnection>.Failure($"LinkedIn did not say whose profile this is, so nothing was connected. {profile.Error}", profile.ErrorCode!);

        var id = LinkedInSignIn.StringOf(profile.Value, "sub");
        if (id is null || !IsProfileId(id))
            return Result<SocialConnection>.Failure("LinkedIn described the profile without a usable id, so it was not connected.", SocialFailureCodes.PlatformRejected);

        var name = LinkedInSignIn.StringOf(profile.Value, "name");
        if (name is null)
            return Result<SocialConnection>.Failure("LinkedIn described the profile without its name, so it was not connected.", SocialFailureCodes.PlatformRejected);

        var connection = new SocialConnection();
        connection.Accounts.Add(new SocialConnectedAccount
        {
            Platform = SocialPlatforms.LinkedInMember,
            PlatformAccountId = id,
            DisplayName = name.Trim(),
            Token = grant.Value.Token,
        });
        return Result<SocialConnection>.Success(connection);
    }

    /// <summary>
    /// LinkedIn gives a 60-day token and a refresh token only to apps it has enabled for programmatic refresh, and GeekSocial
    /// does not keep one. The token is used until it expires; then the profile asks to be reconnected.
    /// </summary>
    public Task<Result<SocialToken>> RefreshTokenAsync(SocialToken token, CancellationToken ct = default) =>
        Task.FromResult(Result<SocialToken>.Failure(
            "GeekSocial keeps no LinkedIn refresh token; reconnect the profile before its 60-day token expires.", SocialFailureCodes.NotSupported));

    /// <summary>Proves the token by asking LinkedIn whose it is. The answer carries no scopes and no expiry.</summary>
    public async Task<Result<SocialTokenStatus>> GetTokenStatusAsync(SocialToken token, CancellationToken ct = default)
    {
        var answer = await _linkedIn.UserInfoAsync(token, ct).ConfigureAwait(false);
        return answer.IsSuccess
            ? Result<SocialTokenStatus>.Success(new SocialTokenStatus { IsValid = true, ExpiresAt = token.ExpiresAt })
            : Result<SocialTokenStatus>.Failure($"LinkedIn did not accept the token. {answer.Error}", answer.ErrorCode!);
    }

    /// <summary>Nothing is subscribed: LinkedIn sends no events about a profile to a self-serve app. The answer says so (Active false).</summary>
    public Task<Result<SocialWebhookSubscription>> EnsureWebhookSubscriptionAsync(
        SocialAccount account, SocialToken token, Uri callbackUrl, CancellationToken ct = default) =>
        Task.FromResult(account.Platform == SocialPlatforms.LinkedInMember
            ? Result<SocialWebhookSubscription>.Success(new SocialWebhookSubscription { Active = false, Fields = new List<string>() })
            : Result<SocialWebhookSubscription>.Failure("This connector serves LinkedIn profiles only.", SocialFailureCodes.InvalidRequest));

    /// <summary>Nothing was ever subscribed, so there is nothing for LinkedIn to stop sending and nothing is sent.</summary>
    public Task<Result<bool>> RemoveWebhookSubscriptionAsync(SocialAccount account, SocialToken token, CancellationToken ct = default) =>
        Task.FromResult(account.Platform == SocialPlatforms.LinkedInMember
            ? Result<bool>.Success(false)
            : Result<bool>.Failure("This connector serves LinkedIn profiles only.", SocialFailureCodes.InvalidRequest));

    /// <summary>True for an id that can be written into <c>urn:li:person:</c> as LinkedIn gives it (letters, digits, - and _).</summary>
    public static bool IsProfileId(string id) => ProfileId().IsMatch(id);

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex ProfileId();
}
