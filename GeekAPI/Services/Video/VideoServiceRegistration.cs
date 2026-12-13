using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator.Generation;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Gcw;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Social.Content;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GeekAPI.Services.Video;

public static class VideoServiceRegistration
{
    /// <summary>
    /// Registers Geek-Video's GeekRepository HTTP client, storyboard copy guardrail validator,
    /// grounded storyboard generator, render job compiler/worker protocol service, demo rate limiter,
    /// single-use SignalR live tickets, and workspace/worker live event broadcaster.
    /// </summary>
    public static IServiceCollection AddVideoServices(this IServiceCollection services)
    {
        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped(sp => new HttpVideoRepository(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
            sp.GetRequiredService<ILogger<HttpVideoRepository>>()));
        services.AddScoped<IVideoRepositoryClient>(sp => sp.GetRequiredService<HttpVideoRepository>());

        services.AddScoped<VideoGuardrailValidator>();
        services.AddSingleton(sp => VideoDemoSampleOptions.FromConfiguration(sp.GetService<IConfiguration>()));
        services.AddSingleton(sp => VideoAccountingWebhookOptions.FromConfiguration(sp.GetService<IConfiguration>()));
        services.AddSingleton<VideoBillingOutboxSignal>();
        services.AddHttpClient(VideoBillingOutboxDispatcher.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddSingleton<DemoVideoSeedGate>();
        services.AddSingleton(sp => new VideoDemoRateLimiter(
            sp.GetService<TimeProvider>(),
            sp.GetRequiredService<VideoDemoSampleOptions>().DailyStoryboardLimit));
        services.AddScoped(sp => new VideoDemoWorkspaceSeeder(
            sp.GetRequiredService<IVideoRepositoryClient>(),
            sp.GetRequiredService<VideoGuardrailValidator>(),
            sp.GetService<VideoDemoSampleOptions>(),
            sp.GetRequiredService<DemoVideoSeedGate>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<VideoDemoWorkspaceSeeder>>()));
        services.AddScoped(sp => new VideoStoryboardGenerator(
            sp.GetRequiredService<IVideoRepositoryClient>(),
            sp.GetRequiredService<VideoGuardrailValidator>(),
            sp.GetService<IBrandBrainStore>(),
            sp.GetService<IGccOwnProjectRepository>(),
            sp.GetService<IGeekCrawlerRagClient>(),
            sp.GetService<IGccCrawlPageReader>(),
            sp.GetService<ISiteCrawls>(),
            sp.GetService<IGccSchemaConstrainedGenerator>(),
            sp.GetService<IContentProviderFactory>(),
            sp.GetService<IWorkspaceStore>(),
            sp.GetService<RepurposingRagAccess>(),
            sp.GetService<VideoLiveEvents>(),
            sp.GetService<VideoDemoRateLimiter>(),
            sp.GetService<IGeekCrawlerRunReader>() ?? sp.GetService<HttpGeekCrawlerRepository>(),
            sp.GetService<SitePages>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<VideoStoryboardGenerator>>(),
            sp.GetService<IHttpClientFactory>()));
        services.AddScoped(sp => new VideoRenderJobService(
            sp.GetRequiredService<IVideoRepositoryClient>(),
            sp.GetRequiredService<VideoGuardrailValidator>(),
            sp.GetService<VideoLiveEvents>(),
            sp.GetService<MediaUploadTokenSigner>(),
            sp.GetService<RepurposingMediaSettings>(),
            sp.GetService<IWorkspaceStore>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<VideoRenderJobService>>(),
            sp.GetService<VideoDemoSampleOptions>(),
            sp.GetService<VideoBillingOutboxSignal>()));
        services.AddScoped(sp => new VideoShortsService(
            sp.GetRequiredService<IVideoRepositoryClient>(),
            sp.GetService<IAgentRunDraftStore>(),
            sp.GetService<VideoRenderJobService>(),
            sp.GetRequiredService<VideoGuardrailValidator>(),
            sp.GetService<DraftCopyValidator>(),
            sp.GetService<IBrandBrainStore>(),
            sp.GetService<VideoLiveEvents>(),
            sp.GetService<IAgentRunNotifier>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<VideoShortsService>>()));
        services.AddScoped(sp => new VideoVisualGenerator(
            sp.GetRequiredService<IVideoRepositoryClient>(),
            sp.GetService<HttpImageGeneratorClient>(),
            sp.GetService<RepurposingImageSettings>(),
            sp.GetService<DrawnMedia>(),
            sp.GetRequiredService<VideoGuardrailValidator>(),
            sp.GetService<VideoLiveEvents>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<VideoVisualGenerator>>()));
        services.AddScoped<IYouTubePublishHook>(sp => sp.GetRequiredService<VideoShortsService>());
        services.AddSingleton<VideoLiveTickets>();
        services.AddSingleton<VideoLiveEvents>();
        services.AddHostedService<VideoBillingOutboxDispatcher>();
        return services;
    }
}
