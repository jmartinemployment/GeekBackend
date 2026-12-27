using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GeekAPI.Services.Publishing.Accounts;

public static class PublishingAccountsRegistration
{
    /// <summary>
    /// Connecting a workspace's own accounts: the settings (read once here, so a half-set or malformed one stops the start; unset, the
    /// account routes answer not_configured), the token protector, the connect state and choice, a connector per platform, the
    /// connect service and the token provider with its per-account renewal locks. The platform clients (<see cref="MetaGraphClient"/>,
    /// <see cref="LinkedInClient"/>, <see cref="YouTubeClient"/>) are GeekSocial's, re-used in place with their own registrations, which
    /// keep every address and token out of the request log.
    /// </summary>
    internal static IServiceCollection AddPublishingAccounts(this IServiceCollection services, Func<string, string?> readEnvironment)
    {
        var settings = PublishingPlatformSettings.From(readEnvironment);
        services.AddSingleton(settings);
        // What was loaded, as yes or no, in the log at start; and a warning for each old setting name still set.
        services.AddHostedService<PublishingSettingsStartReport>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<PublishingTokenProtector>();
        services.AddSingleton<ConnectStateSigner>();
        services.AddSingleton<ConnectChoiceSealer>();
        services.AddSingleton<AccountRenewalLocks>();

        services.AddScoped(sp => new YouTubeChannelConnector(settings.YouTube, sp.GetRequiredService<YouTubeClient>(), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IPlatformConnector>(sp => sp.GetRequiredService<YouTubeChannelConnector>());
        services.AddScoped<IPlatformTokenRenewer>(sp => sp.GetRequiredService<YouTubeChannelConnector>());
        services.AddScoped<IPlatformAccessRevoker>(sp => sp.GetRequiredService<YouTubeChannelConnector>());

        // Google Business Profile signs in through the YouTube app's Google OAuth client and its token endpoints (YouTubeClient); its
        // own client reads the Business Profile APIs and logs nothing itself, so no token reaches the request log.
        services.AddHttpClient<GoogleBusinessClient>(client => client.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers();
        services.AddScoped(sp => new GoogleBusinessConnector(
            settings.YouTube, sp.GetRequiredService<YouTubeClient>(), sp.GetRequiredService<GoogleBusinessClient>(), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IPlatformConnector>(sp => sp.GetRequiredService<GoogleBusinessConnector>());
        services.AddScoped<IPlatformTokenRenewer>(sp => sp.GetRequiredService<GoogleBusinessConnector>());
        services.AddScoped<IPlatformAccessRevoker>(sp => sp.GetRequiredService<GoogleBusinessConnector>());

        services.AddScoped(sp => new LinkedInPagesConnector(settings.LinkedInPages, sp.GetRequiredService<LinkedInClient>(), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IPlatformConnector>(sp => sp.GetRequiredService<LinkedInPagesConnector>());
        services.AddScoped<IPlatformTokenRenewer>(sp => sp.GetRequiredService<LinkedInPagesConnector>());

        services.AddScoped(sp => new LinkedInProfileConnector(settings.LinkedInProfile, sp.GetRequiredService<LinkedInClient>(), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IPlatformConnector>(sp => sp.GetRequiredService<LinkedInProfileConnector>());
        services.AddScoped<IPlatformTokenRenewer>(sp => sp.GetRequiredService<LinkedInProfileConnector>());

        // Facebook Pages and Instagram accounts sign in through the same Meta app and login configuration. Their tokens do not expire.
        services.AddScoped<IPlatformConnector>(sp =>
            new MetaPagesConnector(SocialAccountPlatforms.Facebook, settings, sp.GetRequiredService<MetaGraphClient>()));
        services.AddScoped<IPlatformConnector>(sp =>
            new MetaPagesConnector(SocialAccountPlatforms.Instagram, settings, sp.GetRequiredService<MetaGraphClient>()));

        // Meta Threads signs in through its own Threads API app and refreshes its 60-day long-lived token automatically.
        services.AddHttpClient<ThreadsClient>(client => client.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers();
        services.AddScoped(sp => new ThreadsConnector(
            settings.Threads, sp.GetRequiredService<ThreadsClient>(), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IPlatformConnector>(sp => sp.GetRequiredService<ThreadsConnector>());
        services.AddScoped<IPlatformTokenRenewer>(sp => sp.GetRequiredService<ThreadsConnector>());

        // Instagram API with Instagram Login connects Creator and Business accounts directly without a Facebook Page.
        services.AddHttpClient<InstagramDirectClient>(client => client.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers();
        services.AddScoped(sp => new InstagramDirectConnector(
            settings.InstagramDirect, sp.GetRequiredService<InstagramDirectClient>(), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IPlatformConnector>(sp => sp.GetRequiredService<InstagramDirectConnector>());
        services.AddScoped<IPlatformTokenRenewer>(sp => sp.GetRequiredService<InstagramDirectConnector>());

        services.AddScoped<PlatformConnectors>();
        services.AddScoped<AccountConnectService>();
        services.AddScoped<AccountTokenProvider>();
        return services;
    }
}
