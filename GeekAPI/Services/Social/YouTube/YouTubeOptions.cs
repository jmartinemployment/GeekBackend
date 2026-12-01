namespace GeekAPI.Services.Social.YouTube;

/// <summary>
/// The Google Cloud project's OAuth client for YouTube, read once from environment variables on GeekAPI. A value that is
/// missing is a failure the person sees (not_configured) on the first call that needs it, never a default, so GeekAPI
/// still boots without them.
/// </summary>
public sealed class YouTubeOptions
{
    public const string ClientIdVariable = "GEEK_SOCIAL_YOUTUBE_CLIENT_ID";
    public const string ClientSecretVariable = "GEEK_SOCIAL_YOUTUBE_CLIENT_SECRET";

    /// <summary>
    /// The one scope the connect asks for. <c>youtube.force-ssl</c> ("See, edit, and permanently delete your YouTube
    /// videos, ratings, comments, and captions") is accepted by videos.insert, thumbnails.set, comments.insert and
    /// comments.setModerationStatus (YouTube research, section 6), and Google's guide says to "Request the most narrow
    /// scope that supports your application's functionality." The channels.list page names no scope for <c>mine=true</c>,
    /// so whether this scope also lists the channel is settled by the first real connect.
    /// </summary>
    public const string Scope = "https://www.googleapis.com/auth/youtube.force-ssl";

    /// <summary>
    /// GeekSocial's own address. It is sent as <c>Origin</c> when an upload is opened, because the file is then sent from a
    /// page at this address; Google's upload page says nothing about browsers, so the first real upload settles it.
    /// </summary>
    public const string ScreenOrigin = "https://geek-social.geekatyourspot.com";

    public string? ClientId { get; init; }

    /// <summary>Proves the app at Google's token endpoint. It travels in a form body only and is never logged.</summary>
    public string? ClientSecret { get; init; }

    public static YouTubeOptions FromEnvironment() => From(Environment.GetEnvironmentVariable);

    /// <summary>Reads each variable through <paramref name="read"/>, so a test supplies values without touching the environment.</summary>
    public static YouTubeOptions From(Func<string, string?> read) => new()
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
        return missing.Count == 0 ? null : $"YouTube is not configured: {string.Join(", ", missing)} is not set.";
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
