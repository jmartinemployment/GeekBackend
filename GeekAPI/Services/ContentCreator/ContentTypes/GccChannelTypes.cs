namespace GeekAPI.Services.ContentCreator.ContentTypes;

/// <summary>The content types that are not pages of the site.</summary>
public static class GccChannelTypes
{
    /// <summary>
    /// A "PDF / LinkedIn document": a deck of slides and the LinkedIn post that carries it, as the
    /// type is stored and as the form sends it.
    /// </summary>
    public const string LinkedInDocument = "linkedin-document";

    /// <summary>A "Video script", as the type is stored and as the form sends it.</summary>
    public const string VideoScript = "video-script";
}
