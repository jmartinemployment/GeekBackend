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
        services.AddScoped<GeekAPI.Services.Publishing.Metrics.PostMetricsPull>();
        services.AddSingleton<DailyPostQueue>();
        services.AddHostedService<DailyPostSchedule>();
        return services;
    }
}
