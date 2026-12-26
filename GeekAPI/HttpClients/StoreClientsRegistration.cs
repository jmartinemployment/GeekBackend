using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;

namespace GeekAPI.HttpClients;

public static class StoreClientsRegistration
{
    /// <summary>
    /// The workspace, Content Creator run and Publishing stores over the GeekRepository client: one client of each per request, each
    /// serving the store interfaces of its area.
    /// </summary>
    public static IServiceCollection AddStoreClients(this IServiceCollection services)
    {
        services.AddScoped(sp => new HttpWorkspaceStores(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
            sp.GetRequiredService<ILogger<HttpWorkspaceStores>>()));
        services.AddScoped<IWorkspaceStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IOperatorWorkspaces>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IWorkspaceLogoStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IWorkspaceMemberStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IWorkspaceInviteStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IAgencyPortalStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IBrandBrainStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IBrandMonitorStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IAccountRuleStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IMediaReferenceStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IMediaLibraryStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());
        services.AddScoped<IStagedMediaStore>(sp => sp.GetRequiredService<HttpWorkspaceStores>());

        services.AddScoped(sp => new HttpAgentRunStores(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
            sp.GetRequiredService<ILogger<HttpAgentRunStores>>()));
        services.AddScoped<IAgentRunStore>(sp => sp.GetRequiredService<HttpAgentRunStores>());
        services.AddScoped<IAgentRunStepStore>(sp => sp.GetRequiredService<HttpAgentRunStores>());
        services.AddScoped<IAgentRunDraftStore>(sp => sp.GetRequiredService<HttpAgentRunStores>());
        services.AddScoped<IDailyDraftStore>(sp => sp.GetRequiredService<HttpAgentRunStores>());
        services.AddScoped<IDailyPostPlanStore>(sp => sp.GetRequiredService<HttpAgentRunStores>());
        services.AddScoped<ICtaStore>(sp => sp.GetRequiredService<HttpAgentRunStores>());
        services.AddScoped<IProjectMarkStore>(sp => sp.GetRequiredService<HttpAgentRunStores>());
        services.AddScoped<IPostMetricsStore>(sp => sp.GetRequiredService<HttpAgentRunStores>());
        services.AddScoped<IDraftPublishStore>(sp => sp.GetRequiredService<HttpAgentRunStores>());

        services.AddScoped(sp => new HttpPublishingStores(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
            sp.GetRequiredService<ILogger<HttpPublishingStores>>()));
        services.AddScoped<IPostStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IPostSendingStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<ISocialAccountStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IConnectChoiceStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IDataProtectionKeyStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IPublishingStepFailureStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IPublishingMaintenanceStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IDraftApprovalStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IClientReviewLinkStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IYouTubeQuotaStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IAnalyticsStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IInboxStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IInboxTriageStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IListeningIdeasStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<IStrategyReportStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<ISmartQueueStore>(sp => sp.GetRequiredService<HttpPublishingStores>());
        services.AddScoped<GeekAPI.Services.Workspaces.SocialPortalAliasService>();
        services.AddScoped<GeekAPI.Services.Publishing.Notifications.PublishingAlertMailer>();
        return services;
    }
}
