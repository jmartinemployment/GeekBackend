namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>The daily posts: the writer, the graphics, the day's run, the queue that wakes the schedule, and the schedule itself.</summary>
public static class DailyPostRegistration
{
    public static IServiceCollection AddDailyPosts(this IServiceCollection services)
    {
        services.AddScoped<DailyPostNews>();
        services.AddScoped<DailyPostWriter>();
        services.AddScoped<DailyPostGraphics>();
        services.AddScoped<DailyPostDays>();
        services.AddScoped<CampaignDays>();
        services.AddScoped<ToolShortLinks>();
        services.AddHttpClient(ToolShortLinks.ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GeekAPI-short-link-check/1.0");
        });
        // Approving is scheduling (9 Dec 2026): the Planner's Schedule and an approval schedule through the same DraftPosts.
        services.AddScoped<GeekAPI.Services.Publishing.DraftPosts>();
        services.AddScoped<ApprovedDrafts>();
        services.AddSingleton<ApprovedDraftWork>();
        services.AddSingleton<GeekAPI.Services.Scheduling.IScheduledWork>(sp => sp.GetRequiredService<ApprovedDraftWork>());
        services.AddScoped<GeekAPI.Services.Publishing.Metrics.PostMetricsPull>();
        services.AddSingleton<DailyPostQueue>();
        services.AddHostedService<DailyPostSchedule>();
        return services;
    }
}
