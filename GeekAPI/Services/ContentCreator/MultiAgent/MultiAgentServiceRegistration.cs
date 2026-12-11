using GeekAPI.HttpClients;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Inbox;
using GeekAPI.Services.Publishing.Metrics;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Scheduling;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GeekAPI.Services.ContentCreator.MultiAgent;

public static class MultiAgentServiceRegistration
{
    /// <summary>
    /// Content Creator's multi-agent runs and the Publishing they hand drafts to, on GeekAPI's side: the store clients over
    /// GeekRepository (<see cref="StoreClientsRegistration"/>), account connecting, the RAG-owner gate (read once here, so a malformed
    /// owner stops the start), the demo's copy of the RAG owner's data, the worker's wake queue, the hub notifiers, the run starter, the agents, their judge and the worker that
    /// runs them, the Scheduler and Publishing's senders, and the media server's settings, upload-token signer and clients, the announcement that GeekAPI started, and the staging rule with its pass at the start,
    /// and the drawn files: carousels' PDFs and graphics, with the image provider their pictures are made by.
    /// </summary>
    public static IServiceCollection AddMultiAgentRuns(this IServiceCollection services) =>
        services.AddMultiAgentRuns(Environment.GetEnvironmentVariable);

    internal static IServiceCollection AddMultiAgentRuns(this IServiceCollection services, Func<string, string?> readEnvironment)
    {
        services.AddStoreClients();
        services.AddDataProtection();
        services.AddSingleton<IRepositoryXmlRepository, RepositoryXmlRepository>();
        services.AddOptions<KeyManagementOptions>()
            .Configure<IRepositoryXmlRepository>((options, repository) => options.XmlRepository = repository);
        PublishingAccountsRegistration.AddPublishingAccounts(services, readEnvironment);

        // Who may use the RAG library: GeekOAuth's operator role, read from the request's token (no setting).
        services.AddSingleton(sp => new RepurposingRagAccess(sp.GetRequiredService<IHttpContextAccessor>()));
        // The demo's own copy of the RAG owner's data, made the first time the demo reads its workspace, one fill at a time.
        services.AddSingleton<GeekAPI.Services.Workspaces.DemoFillGate>();
        services.AddScoped<GeekAPI.Services.Workspaces.DemoProjects>();
        services.AddScoped<GeekAPI.Services.Workspaces.IDemoData, GeekAPI.Services.Workspaces.DemoData>();
        services.AddSingleton<RepurposeWorkQueue>();
        services.AddSingleton<IAgentRunNotifier, AgentRunNotifier>();
        services.AddSingleton<IPublishingNotifier, PublishingNotifier>();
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
        // GeekAPI's scheduler loads after the deploy overlap, as the worker's sweep does; the publishing schedule is its first client.
        services.AddScheduler(sp => new SchedulerSettings(sp.GetRequiredService<RepurposeWorkerSettings>().SweepDelay));
        PublishingSendingRegistration.AddPublishingSenders(services);
        services.AddSingleton<RetentionPurgeWork>();
        services.AddSingleton<IScheduledWork>(sp => sp.GetRequiredService<RetentionPurgeWork>());
        services.AddScoped<IPlatformMetricReader, LinkedInMetricReader>();
        services.AddScoped<IPlatformMetricReader, MetaMetricReader>();
        services.AddScoped<IPlatformMetricReader, YouTubeMetricReader>();
        services.AddScoped<MetricSyncService>();
        services.AddSingleton<MetricSyncWork>();
        services.AddSingleton<IScheduledWork>(sp => sp.GetRequiredService<MetricSyncWork>());
        services.AddSingleton<IMetricSyncScheduler>(sp => sp.GetRequiredService<MetricSyncWork>());
        services.AddScoped<InboxPlatformFailureHandler>();
        services.AddScoped<IPlatformInboxClient, MetaInboxClient>();
        services.AddScoped<IPlatformInboxClient, LinkedInInboxClient>();
        services.AddScoped<IPlatformInboxClient, YouTubeInboxClient>();
        services.AddScoped<IInboxWebhookIngestor, InboxWebhookIngestor>();
        services.AddSingleton<InboxSlaWork>();
        services.AddSingleton<IScheduledWork>(sp => sp.GetRequiredService<InboxSlaWork>());
        services.AddSingleton<IInboxSlaScheduler>(sp => sp.GetRequiredService<InboxSlaWork>());
        services.AddScoped<InboxAiClearanceGate>();
        services.AddScoped<InboxTriageService>();
        services.AddSingleton<InboxTriageWake>();
        services.AddHostedService<InboxTriageWorker>();
        services.AddScoped<GeekAPI.Services.Workspaces.BrandStylometricProfiler>();
        services.AddScoped<GeekAPI.Services.Publishing.Listening.ICrawlDiffReader, GeekAPI.Services.Publishing.Listening.HttpCrawlDiffReader>();
        services.AddScoped<GeekAPI.Services.Publishing.Listening.TrendAnalystAgent>();
        services.AddScoped<GeekAPI.Controllers.Publishing.IIdeaRunPromoter, GeekAPI.Controllers.Publishing.RepurposeIdeaRunPromoter>();
        services.AddSingleton<GeekAPI.Services.Publishing.Listening.ListeningDigestWake>();
        services.AddHostedService<GeekAPI.Services.Publishing.Listening.ListeningDigestWorker>();
        services.AddSingleton<GeekAPI.Services.Publishing.Listening.ListeningDigestWork>();
        services.AddSingleton<IScheduledWork>(sp => sp.GetRequiredService<GeekAPI.Services.Publishing.Listening.ListeningDigestWork>());
        services.AddScoped<GeekAPI.Services.Publishing.Strategy.PerformanceStrategistAgent>();
        services.AddScoped<GeekAPI.Services.Publishing.Queues.SmartQueueService>();
        services.AddSingleton<GeekAPI.Services.Publishing.Queues.EvergreenRecycleWork>();
        services.AddSingleton<IScheduledWork>(sp => sp.GetRequiredService<GeekAPI.Services.Publishing.Queues.EvergreenRecycleWork>());
        services.AddScoped<RepurposeVpsHandoff>();
        services.AddScoped<RepurposeWorkflowProcessor>();
        services.AddHostedService<RepurposeOrchestratorWorker>();

        // The media server: read once here, so a half-set or malformed setting stops the start. Unset, the media routes answer not_configured.
        var media = RepurposingMediaSettings.From(readEnvironment);
        services.AddSingleton(media);
        services.AddSingleton<MediaUploadTokenSigner>();
        // Its loggers are removed: a file's signed fetch address (/m/{token}) is a one-hour credential, and the client logs its own failures.
        services.AddHttpClient<IVpsMediaClient, VpsMediaClient>(client =>
        {
            client.Timeout = VpsMediaClient.Timeout;
            if (!media.Configured) return;
            client.BaseAddress = media.BaseUrl;
            client.DefaultRequestHeaders.Add(VpsMediaClient.ApiKeyHeader, media.ApiKey);
        }).RemoveAllLoggers();
        // Once GeekAPI has started, the media server is told so, once: it then sends the reports it held for GeekAPI.
        services.AddHostedService<MediaServerReadyAnnouncement>();
        // The staging rule, run at each event that can clear a staged file, and once over every saved file at GeekAPI's start.
        services.AddScoped<IMediaStaging, MediaStagingRule>();
        // A file GeekAPI draws, staged on the media server like any file: a carousel's PDF, drawn once when its draft is made or its slides
        // are edited, and a graphic at each size its places take, drawn once at planner insertion around a picture the Image Generator
        // makes from the Robot. The image provider is read once here, so a value that is not one of the Image Generator's stops the start.
        services.AddScoped<DrawnMedia>();
        services.AddScoped<CarouselPdfs>();
        services.AddScoped<UnifiedCarouselRenderer>();
        services.AddSingleton(RepurposingImageSettings.From(readEnvironment));
        services.AddScoped<RunGraphics>();
        // An Ad drawn for the account it is posted to, from its account kind's rule, when it is scheduled (Step 2a, Phase E).
        services.AddScoped<AccountAds>();
        services.AddHostedService<MediaStagingStartPass>();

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
