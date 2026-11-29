namespace GeekAPI.Services.Social.LinkedIn;

/// <summary>
/// The LinkedIn developer app's settings, read once from environment variables on GeekAPI. A value that is missing is a
/// failure the person sees (not_configured) on the first call that needs it, never a default, so GeekAPI still boots
/// without them.
/// </summary>
public sealed class LinkedInOptions
{
    public const string ClientIdVariable = "GEEK_SOCIAL_LINKEDIN_CLIENT_ID";
    public const string ClientSecretVariable = "GEEK_SOCIAL_LINKEDIN_CLIENT_SECRET";

    /// <summary>
    /// The scopes the connect asks for: posting as the company Page (<c>w_organization_social</c>, Posts API) and listing
    /// and naming the Pages the person administers (<c>rw_organization_admin</c>, Organization Lookup API; the access
    /// control page lists it with <c>r_organization_admin</c> and does not say which one its finder needs). LinkedIn
    /// invalidates every earlier token when a later login asks for a different set of scopes, so adding comment reading
    /// later means every LinkedIn Page reconnects once.
    /// </summary>
    public static readonly IReadOnlyList<string> Scopes = new[] { "w_organization_social", "rw_organization_admin" };

    public string? ClientId { get; init; }

    /// <summary>Proves the app at LinkedIn's token endpoint. It travels in a form body only and is never logged.</summary>
    public string? ClientSecret { get; init; }

    public static LinkedInOptions FromEnvironment() => From(Environment.GetEnvironmentVariable);

    /// <summary>Reads each variable through <paramref name="read"/>, so a test supplies values without touching the environment.</summary>
    public static LinkedInOptions From(Func<string, string?> read) => new()
    {
        ClientId = Clean(read(ClientIdVariable)),
        ClientSecret = Clean(read(ClientSecretVariable)),
    };

    /// <summary>The names of the variables that are not set, or null when all are.</summary>
    public string? Missing()
    {
        var missing = new List<string>();
        if (ClientId is null) missing.Add(ClientIdVariable);
        if (ClientSecret is null) missing.Add(ClientSecretVariable);
        return missing.Count == 0 ? null : $"LinkedIn is not configured: {string.Join(", ", missing)} is not set.";
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
