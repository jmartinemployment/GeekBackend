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
        services.AddScoped<ToolPageLinks>();
        services.AddHttpClient(ToolPageLinks.ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GeekAPI-tool-page-check/1.0");
        });
        // Approving is scheduling (9 Dec 2026): the Planner's Schedule and an approval schedule through the same DraftPosts.
        services.AddScoped<GeekAPI.Services.Publishing.DraftPosts>();
        services.AddScoped<ApprovedDrafts>();
        // A draft dragged to another time on the Planner's calendar (10 Dec 2026): its post moves with it, or approving's pass schedules it again.
        services.AddScoped<MovedDrafts>();
        // A draft's words edited in the Planner (10 Dec 2026): checked by its writer's rules, its graphic drawn again by the same renderer.
        services.AddScoped<GeekAPI.Services.ContentCreator.Guardrail.DraftCopyValidator>();
        services.AddScoped<IDraftGraphics, DraftGraphics>();
        services.AddScoped<EditedDrafts>();
        services.AddSingleton<ApprovedDraftWork>();
        services.AddSingleton<GeekAPI.Services.Scheduling.IScheduledWork>(sp => sp.GetRequiredService<ApprovedDraftWork>());
        services.AddScoped<GeekAPI.Services.Publishing.Metrics.PostMetricsPull>();
        services.AddSingleton<DailyPostQueue>();
        services.AddHostedService<DailyPostSchedule>();
        return services;
    }
}
