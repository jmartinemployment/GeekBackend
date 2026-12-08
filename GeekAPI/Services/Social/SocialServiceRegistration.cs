using GeekAPI.HttpClients;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.Content;
using GeekAPI.Services.Social.Drafting;
using GeekAPI.Services.Social.LanguageModel;
using GeekAPI.Services.Social.Listener;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Media;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.Orchestration;
using GeekAPI.Services.Social.Publishing;
using GeekAPI.Services.Social.Realtime;
using GeekAPI.Services.Social.Review;
using GeekAPI.Services.Social.Scheduling;
using GeekAPI.Services.Social.YouTube;
using GeekAPI.Services.Social.Sending;
using GeekAPI.Services.Social.Triage;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GeekAPI.Services.Social;

public static class SocialServiceRegistration
{
    /// <summary>
    /// GeekSocial's persistence: the store over repo/social/* and the protector that encrypts
    /// tokens before they reach it. The protector needs GEEK_SOCIAL_ENCRYPTION_KEY only when a
    /// token is stored or read, so a missing key does not stop the service from booting; the
    /// first operation that needs it fails with encryption_unavailable.
    /// </summary>
    public static IServiceCollection AddSocialPersistence(this IServiceCollection services)
    {
        services.AddScoped<ISocialStore>(sp =>
        {
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository");
            var logger = sp.GetRequiredService<ILogger<HttpSocialRepository>>();
            return new HttpSocialRepository(httpClient, logger);
        });
        services.AddScoped<ISocialAccountRemover>(sp => (HttpSocialRepository)sp.GetRequiredService<ISocialStore>());
        services.AddScoped<IContentSourceStore>(sp =>
            new HttpContentSourceRepository(sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository")));
        services.AddScoped<IContentProfileStore>(sp =>
            new HttpContentProfileRepository(sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository")));

        services.AddSingleton<SocialCredentialProtector>();
        services.AddScoped<ISocialTokenProvider, SocialTokenProvider>();
        return services;
    }

    /// <summary>
    /// The agents. The Reviewer is plain code with no state, so one instance serves every caller.
    /// Triage, the drafter and the post writer reach the language model through
    /// <see cref="ISocialModelClient"/>; the one client registered is the provider
    /// <c>LlmProviders__DefaultProvider</c> names (<see cref="SocialModelSettings"/>), or
    /// <see cref="UnconfiguredSocialModelClient"/> when it names none. Every client uses the global
    /// <see cref="Workflow.Providers.LlmConcurrencyGate"/> that AddWorkflow registers. The settings and
    /// the clearance are read here, once: a provider or a platform name that does not exist stops the
    /// service from starting, and an empty clearance clears nothing.
    /// </summary>
    public static IServiceCollection AddSocialAgents(this IServiceCollection services) =>
        services.AddSocialAgents(Environment.GetEnvironmentVariable);

    /// <summary>The agents, with GeekAPI's settings read through <paramref name="readEnvironment"/>, so a test chooses the provider.</summary>
    internal static IServiceCollection AddSocialAgents(this IServiceCollection services, Func<string, string?> readEnvironment)
    {
        var settings = SocialModelSettings.From(readEnvironment);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IOutboundTextReviewer, OutboundTextReviewer>();
        services.AddSingleton(settings);
        services.AddSingleton(SocialAiClearance.From(readEnvironment));
        switch (settings.Provider)
        {
            case SocialModelProviders.Anthropic:
                services.AddHttpClient<ISocialModelClient, AnthropicSocialModelClient>();
                break;
            case SocialModelProviders.OpenAi:
                services.AddHttpClient<ISocialModelClient, OpenAiSocialModelClient>();
                break;
            case SocialModelProviders.Gemini:
                services.AddHttpClient<ISocialModelClient, GeminiSocialModelClient>();
                break;
            case SocialModelProviders.Perplexity:
                services.AddHttpClient<ISocialModelClient, PerplexitySocialModelClient>();
                break;
            case SocialModelProviders.Groq:
                services.AddHttpClient<ISocialModelClient, GroqSocialModelClient>();
                break;
            case null:
                services.AddSingleton<ISocialModelClient, UnconfiguredSocialModelClient>();
                break;
            default:
                throw new InvalidOperationException($"No GeekSocial model client is written for the provider '{settings.Provider}'.");
        }

        services.AddScoped<IEngagementTriage, EngagementTriage>();
        services.AddScoped<IReplyDrafter, ReplyDrafter>();
        services.AddScoped<IPostWriter, PostWriter>();
        services.AddScoped<IShortPostWriter, ShortPostWriter>();
        return services;
    }

    /// <summary>
    /// The Listener's Facebook reader and the orchestrator's intake. The Meta settings are read once
    /// here and a missing one fails the first request that needs it (not_configured), so the service
    /// still boots without them. The reader is registered under the platform string, because every
    /// platform is active at once and each has its own.
    /// </summary>
    public static IServiceCollection AddSocialIntake(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(MetaOptions.FromEnvironment());
        // The default HttpClient request log writes each address at Information. Meta's addresses carry
        // ids and, for debug_token, the token being checked, so this client logs nothing itself; every
        // failure is logged by the caller with its code.
        services.AddHttpClient<MetaGraphClient>(client =>
        {
            client.BaseAddress = new Uri("https://graph.facebook.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        }).RemoveAllLoggers();
        services.AddKeyedScoped<ISocialEngagementReader>(
            SocialPlatforms.Facebook,
            (sp, _) => new MetaEngagementReader(
                sp.GetRequiredService<MetaOptions>(),
                sp.GetRequiredService<MetaGraphClient>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<MetaEngagementReader>>()));

        services.AddSingleton<SocialWake>();
        services.AddSingleton<ISocialRealtime, SocialRealtimeNotifier>();
        services.AddScoped<SocialResync>();

        // One orchestrator: the hosted service and the instance the operator routes call are the same.
        services.AddSingleton<SocialOrchestrator>();
        services.AddHostedService(sp => sp.GetRequiredService<SocialOrchestrator>());
        return services;
    }

    /// <summary>
    /// The Content screen's own services. They are over the Content Creator's (its repository, job store, runner and
    /// Repurpose), which the app registers outside GeekSocial, so this is called after those are.
    /// </summary>
    public static IServiceCollection AddSocialContent(this IServiceCollection services)
    {
        // A person's own Content Creator projects, read as that person and no one else.
        services.AddScoped<IGccOwnProjectRepository>(sp =>
            new HttpGccOwnProjectRepository(sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository")));
        services.AddSingleton<ContentRunWatch>();
        services.AddMemoryCache();
        // The newest finished crawl of the person's site, not only the project's own (Step 2b).
        services.AddScoped<ISiteCrawls, SiteCrawls>();
        // The pages of the person's site from its newest crawl, to start a batch from (Step 2c).
        services.AddScoped<SitePages>();
        services.AddScoped<IContentPageAddress, ContentPageAddress>();
        // Content Creator's own Repurpose, so a script written from GeekSocial passes every gate one written there does.
        services.AddTransient<GeekAPI.Controllers.ContentCreator.GccProjectsController>();
        return services;
    }

    /// <summary>
    /// The Connector, the Sender and the send step, and the operator's actions. The Connector, the
    /// publisher and the writer are registered under the platform string, as the reader is. Facebook has
    /// all of them; Instagram has a publisher and a webhook remover (its accounts connect through the
    /// Facebook login). A platform without one answers not_supported or not_configured.
    /// </summary>
    public static IServiceCollection AddSocialSending(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDataProtection();
        services.AddKeyedScoped<ISocialAccountConnector>(
            SocialPlatforms.Facebook,
            (sp, _) => new MetaAccountConnector(
                sp.GetRequiredService<MetaOptions>(),
                sp.GetRequiredService<MetaGraphClient>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddKeyedScoped<ISocialBusinessConnector>(
            SocialPlatforms.Facebook,
            (sp, _) => (MetaAccountConnector)sp.GetRequiredKeyedService<ISocialAccountConnector>(SocialPlatforms.Facebook));
        services.AddScoped<SocialBusinessService>();
        services.AddKeyedScoped<ISocialWebhookRemover>(
            SocialPlatforms.Facebook,
            (sp, _) => (MetaAccountConnector)sp.GetRequiredKeyedService<ISocialAccountConnector>(SocialPlatforms.Facebook));
        // Instagram has no sign-in of its own: its accounts come with the Page login, so the Facebook connector
        // connects them and is also the one that stops an Instagram account's events.
        services.AddKeyedScoped<ISocialWebhookRemover>(
            SocialPlatforms.Instagram,
            (sp, _) => (MetaAccountConnector)sp.GetRequiredKeyedService<ISocialAccountConnector>(SocialPlatforms.Facebook));
        // LinkedIn company Pages: the connect only, until LinkedIn grants the app Community Management access and a
        // first real connect proves it. Its client logs nothing itself, as Meta's does; every failure is logged by the caller.
        services.AddSingleton(LinkedInOptions.FromEnvironment());
        services.AddHttpClient<LinkedInClient>(client =>
        {
            client.BaseAddress = new Uri("https://api.linkedin.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        }).RemoveAllLoggers();
        // Pictures and videos a LinkedIn post carries: fetched from the person's public address (every connection checked
        // as public, see PublicMediaFetcher) and uploaded to LinkedIn's signed upload addresses. Neither client logs, so no
        // address the person gave and no signed upload address reaches a log.
        services.AddHttpClient<PublicMediaFetcher>(client => client.Timeout = TimeSpan.FromMinutes(1))
            .ConfigurePrimaryHttpMessageHandler(PublicMediaFetcher.CreateHandler)
            .RemoveAllLoggers();
        services.AddHttpClient<LinkedInMediaUploader>(client => client.Timeout = TimeSpan.FromMinutes(5)).RemoveAllLoggers();
        services.AddKeyedScoped<ISocialAccountConnector>(
            SocialPlatforms.LinkedInOrganization,
            (sp, _) => new LinkedInAccountConnector(
                sp.GetRequiredService<LinkedInOptions>(),
                sp.GetRequiredService<LinkedInClient>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddKeyedScoped<ISocialWebhookRemover>(
            SocialPlatforms.LinkedInOrganization,
            (sp, _) => (LinkedInAccountConnector)sp.GetRequiredKeyedService<ISocialAccountConnector>(SocialPlatforms.LinkedInOrganization));
        // A person's own LinkedIn profile: a second LinkedIn app (LinkedInMemberOptions says why), the same client, the same
        // publisher. It is posted to only; LinkedIn lets no new app read a profile's comments.
        services.AddSingleton(LinkedInMemberOptions.FromEnvironment());
        services.AddKeyedScoped<ISocialAccountConnector>(
            SocialPlatforms.LinkedInMember,
            (sp, _) => new LinkedInMemberConnector(
                sp.GetRequiredService<LinkedInMemberOptions>(),
                sp.GetRequiredService<LinkedInClient>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddKeyedScoped<ISocialWebhookRemover>(
            SocialPlatforms.LinkedInMember,
            (sp, _) => (LinkedInMemberConnector)sp.GetRequiredKeyedService<ISocialAccountConnector>(SocialPlatforms.LinkedInMember));
        // YouTube channels: the connect (first real one 2026-12-01) and the opening of a video upload. Its client logs
        // nothing itself; every failure is logged by the caller.
        services.AddSingleton(YouTubeOptions.FromEnvironment());
        services.AddHttpClient<YouTubeClient>(client =>
        {
            client.BaseAddress = new Uri("https://www.googleapis.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        }).RemoveAllLoggers();
        services.AddKeyedScoped<ISocialAccountConnector>(
            SocialPlatforms.YouTube,
            (sp, _) => new YouTubeAccountConnector(
                sp.GetRequiredService<YouTubeOptions>(),
                sp.GetRequiredService<YouTubeClient>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddKeyedScoped<ISocialWebhookRemover>(
            SocialPlatforms.YouTube,
            (sp, _) => (YouTubeAccountConnector)sp.GetRequiredKeyedService<ISocialAccountConnector>(SocialPlatforms.YouTube));
        services.AddKeyedScoped<ISocialAccessRevoker>(
            SocialPlatforms.YouTube,
            (sp, _) => (YouTubeAccountConnector)sp.GetRequiredKeyedService<ISocialAccountConnector>(SocialPlatforms.YouTube));
        services.AddKeyedScoped<ISocialVideoUploader>(
            SocialPlatforms.YouTube,
            (sp, _) => new YouTubeVideoUploader(
                (YouTubeAccountConnector)sp.GetRequiredKeyedService<ISocialAccountConnector>(SocialPlatforms.YouTube),
                sp.GetRequiredService<YouTubeClient>()));
        services.AddKeyedScoped<ISocialPublisher>(
            SocialPlatforms.Facebook,
            (sp, _) => new MetaPublisher(sp.GetRequiredService<MetaGraphClient>(), sp.GetRequiredService<TimeProvider>()));
        services.AddKeyedScoped<ISocialPublisher>(
            SocialPlatforms.Instagram,
            (sp, _) => new InstagramPublisher(sp.GetRequiredService<MetaGraphClient>(), sp.GetRequiredService<TimeProvider>()));
        foreach (var linkedIn in new[] { SocialPlatforms.LinkedInOrganization, SocialPlatforms.LinkedInMember })
        {
            services.AddKeyedScoped<ISocialPublisher>(
                linkedIn,
                (sp, key) => new LinkedInPublisher(
                    (string)key!,
                    sp.GetRequiredService<LinkedInClient>(),
                    sp.GetRequiredService<LinkedInMediaUploader>(),
                    sp.GetRequiredService<PublicMediaFetcher>(),
                    sp.GetRequiredService<TimeProvider>()));
        }

        services.AddKeyedScoped<ISocialEngagementWriter>(
            SocialPlatforms.Facebook,
            (sp, _) => new MetaEngagementWriter(sp.GetRequiredService<MetaGraphClient>()));
        // LinkedIn company Pages: comments are read by Resync (no webhook route: see LinkedInEngagementReader), and
        // replies and reactions are sent as the Page.
        services.AddKeyedScoped<ISocialEngagementReader>(
            SocialPlatforms.LinkedInOrganization,
            (sp, _) => new LinkedInEngagementReader(sp.GetRequiredService<LinkedInClient>()));
        services.AddKeyedScoped<ISocialEngagementWriter>(
            SocialPlatforms.LinkedInOrganization,
            (sp, _) => new LinkedInEngagementWriter(sp.GetRequiredService<LinkedInClient>()));

        services.AddScoped<SocialSender>();
        services.AddScoped<ISocialSendStep, SocialSendStep>();
        services.AddScoped<SocialOperatorActions>();

        // Held posts: one single-shot in-memory timer per post, no polling. The scheduler is the hosted service and the
        // instance the operator actions arm and disarm; the runner it opens a scope for sends through SocialOperatorActions.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<HeldPostScheduler>();
        services.AddSingleton<IHeldPostScheduler>(sp => sp.GetRequiredService<HeldPostScheduler>());
        services.AddHostedService(sp => sp.GetRequiredService<HeldPostScheduler>());
        services.AddScoped<IHeldPostRunner, HeldPostRunner>();

        services.AddScoped<ShortPostService>();
        services.AddScoped<OwnSiteArticles>();
        services.AddScoped<SocialDisconnectService>();
        services.AddScoped<MetaDeletionService>();
        services.AddScoped<SocialConnectService>();
        return services;
    }
}
