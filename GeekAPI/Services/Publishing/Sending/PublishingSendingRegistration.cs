using System.Globalization;
using GeekAPI.Services.Scheduling;
using GeekAPI.Services.Social.LinkedIn;

namespace GeekAPI.Services.Publishing.Sending;

public static class PublishingSendingRegistration
{
    /// <summary>
    /// The publishers a scheduled post is sent through, one per kind of post and account (plan, Step 6: "What can be published, and
    /// how"): a LinkedIn text post, carousel and graphic (Page or profile), a YouTube Short, an Instagram and a Facebook Reel, a Facebook
    /// text post and graphic, and an Instagram graphic (plans/screens.md, Stage 2 item 6). An ad is never a post: it is copied out. The
    /// schedule route refuses a post no publisher sends, so registering one is what opens scheduling for it. Each is one for the app's
    /// life, as the scheduler is, and takes the account's token and the platform's client from a scope of its own per send. The
    /// Documents API upload client logs nothing itself, so no signed LinkedIn upload address reaches a log.
    /// <para>
    /// Then the publishing schedule on GeekAPI's scheduler (<see cref="SchedulingServiceRegistration.AddScheduler"/>): a post's send and
    /// a Reel's preparation, each a kind of scheduled work, and the schedule the routes watch and forget posts through.
    /// </para>
    /// </summary>
    internal static IServiceCollection AddPublishingSenders(this IServiceCollection services)
    {
        services.AddOptions<YouTubeQuotaOptions>()
            .BindConfiguration(YouTubeQuotaOptions.SectionName)
            .Configure<IServiceProvider>((options, sp) =>
            {
                var section = sp.GetService<IConfiguration>()
                    ?.GetSection($"{YouTubeQuotaOptions.SectionName}:{nameof(YouTubeQuotaOptions.WorkspaceOverrides)}");
                if (section is null) return;
                foreach (var child in section.GetChildren())
                {
                    if (Guid.TryParse(child.Key, out var workspaceId)
                        && int.TryParse(child.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var units))
                    {
                        options.WorkspaceOverrides[workspaceId] = units;
                    }
                }
            });
        services.AddScoped<YouTubeQuotaGuard>();
        services.AddHttpClient<LinkedInDocumentUploader>(client => client.Timeout = LinkedInDocumentUploader.Timeout).RemoveAllLoggers();
        if (!services.Any(d => d.ServiceType == typeof(LinkedInMediaUploader)))
        {
            services.AddHttpClient<LinkedInMediaUploader>(client => client.Timeout = TimeSpan.FromMinutes(5)).RemoveAllLoggers();
        }
        services.AddHttpClient<VpsMediaStreamClient>(client => client.Timeout = Timeout.InfiniteTimeSpan).RemoveAllLoggers();
        services.AddSingleton<IPostPublisher, LinkedInPostPublisher>();
        services.AddSingleton<IPostPublisher, LinkedInCarouselPublisher>();
        services.AddSingleton<IPostPublisher, LinkedInShortVideoPublisher>();
        services.AddSingleton<IPostPublisher, YouTubeShortPublisher>();
        services.AddSingleton<IPostPublisher, YouTubeLongFormPublisher>();
        services.AddSingleton<IPostPublisher, InstagramReelPublisher>();
        services.AddSingleton<IPostPublisher, FacebookReelPublisher>();
        services.AddSingleton<IPostPublisher, LinkedInGraphicPublisher>();
        services.AddSingleton<IPostPublisher, FacebookTextPostPublisher>();
        services.AddSingleton<IPostPublisher, FacebookGraphicPublisher>();
        services.AddSingleton<IPostPublisher, FacebookCarouselPublisher>();
        services.AddSingleton<IPostPublisher, InstagramGraphicPublisher>();
        services.AddSingleton<IPostPublisher, InstagramCarouselPublisher>();
        // A daily graphic for Google Business Profile, as a local post through a connected location (9 Dec 2026).
        services.AddSingleton<IPostPublisher, GoogleBusinessGraphicPublisher>();
        // Meta Threads: text posts, single images, multi-image carousels, and short videos.
        services.AddSingleton<IPostPublisher, ThreadsTextPostPublisher>();
        services.AddSingleton<IPostPublisher, ThreadsGraphicPublisher>();
        services.AddSingleton<IPostPublisher, ThreadsCarouselPublisher>();
        services.AddSingleton<IPostPublisher, ThreadsShortVideoPublisher>();
        // Instagram Direct (Instagram API with Instagram Login, no Facebook Page required).
        services.AddSingleton<IPostPublisher, InstagramDirectGraphicPublisher>();
        services.AddSingleton<IPostPublisher, InstagramDirectCarouselPublisher>();
        services.AddSingleton<IPostPublisher, InstagramDirectReelPublisher>();
        services.AddSingleton<PostPublishers>();
        services.AddSingleton<PostSendWork>();
        services.AddSingleton<IScheduledWork>(sp => sp.GetRequiredService<PostSendWork>());
        services.AddSingleton<IPostRelease>(sp => sp.GetRequiredService<PostSendWork>());
        services.AddSingleton<IScheduledWork, ReelPrepareWork>();
        services.AddSingleton<IPublishSchedule, PublishSchedule>();
        return services;
    }
}
