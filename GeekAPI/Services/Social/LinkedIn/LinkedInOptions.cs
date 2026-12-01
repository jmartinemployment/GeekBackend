namespace GeekAPI.Services.Social.LinkedIn;

/// <summary>The LinkedIn app that connects company Pages (the Community Management product). See <see cref="LinkedInApp"/>.</summary>
public sealed class LinkedInOptions : LinkedInApp
{
    public const string ClientIdVariable = "GEEK_SOCIAL_LINKEDIN_CLIENT_ID";
    public const string ClientSecretVariable = "GEEK_SOCIAL_LINKEDIN_CLIENT_SECRET";

    /// <summary>
    /// The scopes the connect asks for: posting as the company Page (<c>w_organization_social</c>, Posts API), listing
    /// and naming the Pages the person administers (<c>rw_organization_admin</c>, Organization Lookup API; the access
    /// control page lists it with <c>r_organization_admin</c> and does not say which one its finder needs), and reading
    /// and writing comments and reactions as the Page (<c>r_organization_social_feed</c> and
    /// <c>w_organization_social_feed</c>, the scopes the Comments and Reactions API pages name). LinkedIn invalidates
    /// every earlier token when a later login asks for a different set of scopes, so the comment scopes were added
    /// (2026-11-29) before any Page was connected.
    /// </summary>
    public static readonly IReadOnlyList<string> Scopes = new[]
    {
        "w_organization_social", "rw_organization_admin", "r_organization_social_feed", "w_organization_social_feed",
    };

    public override IReadOnlyList<string> AskedScopes => Scopes;

    protected override string Name => "LinkedIn";

    protected override string IdVariable => ClientIdVariable;

    protected override string SecretVariable => ClientSecretVariable;

    public static LinkedInOptions FromEnvironment() => From(Environment.GetEnvironmentVariable);

    /// <summary>Reads each variable through <paramref name="read"/>, so a test supplies values without touching the environment.</summary>
    public static LinkedInOptions From(Func<string, string?> read) => new()
    {
        ClientId = Clean(read(ClientIdVariable)),
        ClientSecret = Clean(read(ClientSecretVariable)),
    };
}
