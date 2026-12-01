namespace GeekAPI.Services.Social.LinkedIn;

/// <summary>
/// The LinkedIn app that connects a person's own profile. Its two products, Share on LinkedIn and Sign In with LinkedIn
/// using OpenID Connect, are self-serve: LinkedIn adds them without a review. See <see cref="LinkedInApp"/>.
/// </summary>
public sealed class LinkedInMemberOptions : LinkedInApp
{
    public const string ClientIdVariable = "GEEK_SOCIAL_LINKEDIN_MEMBER_CLIENT_ID";
    public const string ClientSecretVariable = "GEEK_SOCIAL_LINKEDIN_MEMBER_CLIENT_SECRET";

    /// <summary>The one scope posting needs. A sign-in that did not grant it is refused.</summary>
    public const string PostScope = "w_member_social";

    /// <summary>Who the person is (<c>openid profile</c>, for the profile's id and name) and posting as them.</summary>
    public static readonly IReadOnlyList<string> Scopes = new[] { "openid", "profile", PostScope };

    public override IReadOnlyList<string> AskedScopes => Scopes;

    protected override string Name => "LinkedIn profile sign-in";

    protected override string IdVariable => ClientIdVariable;

    protected override string SecretVariable => ClientSecretVariable;

    public static LinkedInMemberOptions FromEnvironment() => From(Environment.GetEnvironmentVariable);

    /// <summary>Reads each variable through <paramref name="read"/>, so a test supplies values without touching the environment.</summary>
    public static LinkedInMemberOptions From(Func<string, string?> read) => new()
    {
        ClientId = Clean(read(ClientIdVariable)),
        ClientSecret = Clean(read(ClientSecretVariable)),
    };
}
