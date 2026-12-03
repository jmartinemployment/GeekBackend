namespace GeekAPI.Services.Repurposing.Publishing;

public static class PublishingServiceRegistration
{
    /// <summary>
    /// The publishers the publish scheduler sends through, one per kind of post and account (plan, Step 6: "What can be published, and
    /// how"): a LinkedIn text post and a LinkedIn carousel (Page or profile), a YouTube Short, and an Instagram and a Facebook Reel. The
    /// schedule route refuses a post no publisher sends, so registering one is what opens scheduling for it. Each is one for the app's
    /// life, as the scheduler is, and takes the account's token and the platform's client from a scope of its own per send. The
    /// Documents API upload client logs nothing itself, so no signed LinkedIn upload address reaches a log.
    /// </summary>
    internal static IServiceCollection AddRepurposingPublishers(this IServiceCollection services)
    {
        services.AddHttpClient<LinkedInDocumentUploader>(client => client.Timeout = LinkedInDocumentUploader.Timeout).RemoveAllLoggers();
        services.AddSingleton<IHeldPostPublisher, LinkedInPostPublisher>();
        services.AddSingleton<IHeldPostPublisher, LinkedInCarouselPublisher>();
        services.AddSingleton<IHeldPostPublisher, YouTubeShortPublisher>();
        services.AddSingleton<IHeldPostPublisher, InstagramReelPublisher>();
        services.AddSingleton<IHeldPostPublisher, FacebookReelPublisher>();
        return services;
    }
}
