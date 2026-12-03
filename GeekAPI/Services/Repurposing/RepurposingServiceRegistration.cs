using GeekAPI.HttpClients;
using GeekAPI.Services.Repurposing.Agents;
using GeekAPI.Services.Repurposing.Media;
using GeekApplication.Interfaces.Repurposing;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GeekAPI.Services.Repurposing;

public static class RepurposingServiceRegistration
{
    /// <summary>
    /// Geek-Social-v2's GeekAPI side: its store over repo/repurposing/* (one <see cref="HttpRepurposingRepository"/> per request,
    /// serving all five store interfaces), the RAG-owner gate (read once here, so a malformed owner stops the start), the worker's
    /// wake queue, the hub notifier, the run starter, the agents, their judge and the worker that runs them, and the media server's
    /// settings, upload-token signer and client.
    /// </summary>
    public static IServiceCollection AddRepurposing(this IServiceCollection services) =>
        services.AddRepurposing(Environment.GetEnvironmentVariable);

    internal static IServiceCollection AddRepurposing(this IServiceCollection services, Func<string, string?> readEnvironment)
    {
        services.AddScoped(sp => new HttpRepurposingRepository(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
            sp.GetRequiredService<ILogger<HttpRepurposingRepository>>()));
        services.AddScoped<IRepurposingTenantStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<IRepurposeWorkflowStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<IWorkflowStepLogStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<IRepurposingCtaStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<IHeldPostStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<IHeldPostSendingStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<ISocialAccountStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<IConnectChoiceStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        Platforms.PlatformsServiceRegistration.AddRepurposingPlatforms(services, readEnvironment);

        services.AddSingleton(RepurposingRagAccess.From(readEnvironment));
        services.AddSingleton<RepurposeWorkQueue>();
        services.AddSingleton<IRepurposeProgressNotifier, RepurposeProgressNotifier>();
        services.AddScoped<RepurposeWorkflowStarter>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(RepurposingAgentSettings.From(readEnvironment));
        services.AddScoped<RepurposeAgentRunner>();

        // The agents' judge and the carousel measure it shares with the carousel agent, the orchestrator, and the durable worker.
        services.AddSingleton<ICarouselFitter, CarouselDeckFitter>();
        services.AddSingleton<ChannelQaJudge>();
        services.AddScoped<RepurposeOrchestrator>();
        services.AddSingleton(RepurposeWorkerSettings.From(readEnvironment));
        services.AddSingleton<RepurposeLeaseTimers>();
        services.AddSingleton<RepurposeVpsWatchdog>();
        services.AddSingleton<IVpsWaitWatch>(sp => sp.GetRequiredService<RepurposeVpsWatchdog>());
        services.AddHostedService(sp => sp.GetRequiredService<RepurposeVpsWatchdog>());
        services.AddSingleton(sp => Publishing.PublishSchedulerSettings.From(sp.GetRequiredService<RepurposeWorkerSettings>()));
        Publishing.PublishingServiceRegistration.AddRepurposingPublishers(services);
        services.AddSingleton<Publishing.RepurposingPublishScheduler>();
        services.AddSingleton<Publishing.IPublishSchedule>(sp => sp.GetRequiredService<Publishing.RepurposingPublishScheduler>());
        services.AddHostedService(sp => sp.GetRequiredService<Publishing.RepurposingPublishScheduler>());
        services.AddScoped<RepurposeVpsHandoff>();
        services.AddScoped<RepurposeWorkflowProcessor>();
        services.AddHostedService<RepurposeOrchestratorWorker>();

        // The media server: read once here, so a half-set or malformed setting stops the start. Unset, the media routes answer not_configured.
        var media = RepurposingMediaSettings.From(readEnvironment);
        services.AddSingleton(media);
        services.AddSingleton<MediaUploadTokenSigner>();
        services.AddHttpClient<IVpsMediaClient, VpsMediaClient>(client =>
        {
            client.Timeout = VpsMediaClient.Timeout;
            if (!media.Configured) return;
            client.BaseAddress = media.BaseUrl;
            client.DefaultRequestHeaders.Add(VpsMediaClient.ApiKeyHeader, media.ApiKey);
        });

        // The push to YouTube lasts as long as the upload, so it has a client of its own with no HttpClient timeout; each push is held
        // to its own limit (VpsMediaPushClient.PushLimit). Its body carries the YouTube upload address, so it logs nothing itself.
        services.AddHttpClient<VpsMediaPushClient>(client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            if (!media.Configured) return;
            client.BaseAddress = media.BaseUrl;
            client.DefaultRequestHeaders.Add(VpsMediaClient.ApiKeyHeader, media.ApiKey);
        }).RemoveAllLoggers();
        return services;
    }
}
