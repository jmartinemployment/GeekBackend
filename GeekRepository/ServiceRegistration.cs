using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using GeekApplication.Interfaces;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentWriterV3;
using GeekApplication.Interfaces.ContentWriterV4;
using GeekApplication.Interfaces.Social;
using GeekRepository.Infrastructure;
using GeekRepository.Repositories;
using GeekRepository.Repositories.Aeo;
using GeekRepository.Repositories.Blog;
using GeekRepository.Repositories.Content;
using GeekRepository.Repositories.ContentCreator;
using GeekRepository.Repositories.ContentWriterV3;
using GeekRepository.Repositories.ContentWriterV4;
using GeekRepository.Repositories.Social;
using GeekRepository.Repositories.Crm;
using GeekApplication.Interfaces.Voice;
using GeekRepository.Repositories.Voice;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekRepository.Repositories.ContentCreator.MultiAgent;
using GeekRepository.Repositories.Publishing;
using GeekRepository.Repositories.Workspaces;
using GeekApplication.Interfaces.Crm;
using GeekApplication.Interfaces.Catering;
using GeekRepository.Repositories.Catering;
using GeekRepository.Repositories.Visitors;
using GeekRepository.Services;

namespace GeekRepository;

public static class ServiceRegistration
{
    public static IServiceCollection AddGeekRepository(
        this IServiceCollection services,
        string connectionString)
    {
        services.AddSingleton<IDbConnectionFactory>(
            _ => new NpgsqlConnectionFactory(connectionString));

        services.AddScoped<AmbientDbContext>();
        services.AddScoped<IAmbientDbContext>(sp => sp.GetRequiredService<AmbientDbContext>());
        services.AddScoped<IUnitOfWork, SqlUnitOfWork>();

        services.AddScoped<ICaseStudyRepository, CaseStudyRepository>();
        services.AddScoped<IDepartmentRepository, DepartmentRepository>();
        services.AddScoped<IUseCaseRepository, UseCaseRepository>();
        services.AddScoped<IBlogRepository, BlogRepository>();
        services.AddScoped<IWebPostRepository, WebPostRepository>();

        // Content Writer V3 Repositories
        services.AddScoped<IWorkspaceRepository, WorkspaceRepository>();
        services.AddScoped<IClientRepository, ClientRepository>();
        services.AddScoped<IContentCampaignRepository, ContentCampaignRepository>();
        services.AddScoped<IContentAssetRepository, ContentAssetRepository>();
        services.AddScoped<IContentAssetVersionRepository, ContentAssetVersionRepository>();
        services.AddScoped<IStrategyBriefRepository, StrategyBriefRepository>();
        services.AddScoped<IPublicationRepository, PublicationRepository>();
        services.AddScoped<IPainPointRepository, PainPointRepository>();
        services.AddScoped<IPainPointEvidenceLinkRepository, PainPointEvidenceLinkRepository>();
        services.AddScoped<IResearchRunRepository, ResearchRunRepository>();
        services.AddScoped<IResearchSourceRepository, ResearchSourceRepository>();
        services.AddScoped<IResearchEvidenceRepository, ResearchEvidenceRepository>();
        services.AddScoped<IReconciliationProposalRepository, ReconciliationProposalRepository>();
        services.AddScoped<IKeywordCandidateRepository, KeywordCandidateRepository>();
        services.AddScoped<IJobRepository, JobRepository>();
        services.AddScoped<IReviewCommentRepository, ReviewCommentRepository>();
        services.AddScoped<IApprovalEventRepository, ApprovalEventRepository>();
        services.AddScoped<IPublicationEventRepository, PublicationEventRepository>();
        services.AddScoped<IClientProfileRepository, ClientProfileRepository>();
        services.AddScoped<IClientProfileVersionRepository, ClientProfileVersionRepository>();
        services.AddScoped<IClientBrandVoiceLinkRepository, ClientBrandVoiceLinkRepository>();

        // Content Writer V4
        services.AddScoped<IBrandVoiceRepository, BrandVoiceRepository>();
        services.AddScoped<ISocialScheduleRepository, SocialScheduleRepository>();

        // Geek Content Creator
        services.AddScoped<IGccCreateRepository, GccCreateRepository>();
        services.AddScoped<IGccArtifactRepository, GccArtifactRepository>();
        services.AddScoped<IGccArtifactVersionRepository, GccArtifactVersionRepository>();
        services.AddScoped<IGccApprovalEventRepository, GccApprovalEventRepository>();
        services.AddScoped<IGccPartnerExtractionBankRepository, GccPartnerExtractionBankRepository>();
        services.AddScoped<IGccSiteAnalysisRepository, GccSiteAnalysisRepository>();
        services.AddScoped<IGccClientRepository, GccClientRepository>();
        services.AddScoped<IGccProjectRepository, GccProjectRepository>();
        services.AddScoped<IGccOwnProjectRepository, GccOwnProjectRepository>();
        services.AddScoped<IGccTenancy, GccTenancyRepository>();
        services.AddScoped<IGccGenerateJobRepository, GccGenerateJobRepository>();
        services.AddScoped<IGccBriefBackfillRepository, GccBriefBackfillRepository>();
        services.AddScoped<IGccProjectPageRepository, GccProjectPageRepository>();
        services.AddScoped<IGccVersionEvidenceRepository, GccVersionEvidenceRepository>();
        services.AddScoped<IGccTaskRepository, GccTaskRepository>();
        services.AddScoped<IGccDeliverableRepository, GccDeliverableRepository>();

        var mongoConnectionString = Environment.GetEnvironmentVariable("MONGO_CRAWLER_URL")
            ?? "mongodb://localhost:27017";
        services.AddSingleton<IMongoGeekCrawlerService>(sp =>
            new MongoGeekCrawlerService(
                mongoConnectionString,
                sp.GetRequiredService<ILogger<MongoGeekCrawlerService>>()));

        // Website visitors (geek_visitors): a schema in this service's own database, through
        // VisitorsDbContext, which Program.cs registers against DATABASE_URL. Not Mongo: Mongo is
        // the crawl store only (AGENTS.md, Jeff 2026-10-26).
        services.AddScoped<IVisitorRepository, VisitorRepository>();

        // GeekSocial (geek_social): the same arrangement, through SocialDbContext. The clock is
        // injected so retention deadlines and a draft's creation time are testable.
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<ISocialStore, SocialRepository>();
        services.AddScoped<ISocialAccountRemover>(sp => (SocialRepository)sp.GetRequiredService<ISocialStore>());
        services.AddScoped<IContentSourceStore, ContentSourceRepository>();
        services.AddScoped<IContentProfileStore, ContentProfileRepository>();

        // OrderStack Catering (geek_catering), through CateringDbContext.
        services.AddScoped<ICateringBusinessStore, CateringBusinessRepository>();
        services.AddScoped<ICateringFileStore, CateringFileRepository>();
        services.AddScoped<ICateringMenuStore, CateringMenuRepository>();
        services.AddScoped<ICateringJobStore, CateringJobRepository>();
        services.AddScoped<ICateringLedgerStore, CateringLedgerRepository>();
        services.AddScoped<ICateringBooksEventStore, CateringBooksEventRepository>();
        services.AddScoped<ICateringEmailStore, CateringEmailRepository>();
        services.AddScoped<ICateringFrameStore, CateringFrameRepository>();
        services.AddScoped<ICateringProductionStore, CateringProductionRepository>();
        services.AddScoped<ICateringOperationsStore, CateringOperationsRepository>();
        services.AddScoped<ICateringPortalStore, CateringPortalRepository>();
        services.AddScoped<ICateringSupplierStore, CateringSupplierRepository>();

        // Geek-CRM (geek_crm), through CrmDbContext.
        services.AddScoped<ICrmTenantScope, PostgresCrmTenantScope>();
        services.AddScoped<CrmRepository>();
        services.AddScoped<ICrmStore>(sp => sp.GetRequiredService<CrmRepository>());
        services.AddScoped<ICrmPlatformStore>(sp => sp.GetRequiredService<CrmRepository>());
        services.AddScoped<ICrmWorkStore>(sp => sp.GetRequiredService<CrmRepository>());

        // Geek-Receptionist v1 (geek_voice): tenant data for /internal/v1/*, over Dapper. docs/Geek-Receptionist.md.
        services.AddScoped<IVoiceStore, VoiceRepository>();
        services.AddScoped<IVoiceSignupAnswerStore, VoiceRepository>();
        services.AddScoped<IVoiceOwnerStore, VoiceOwnerRepository>();
        services.AddScoped<IVoiceBillingStore, VoiceBillingRepository>();

        // Workspaces, Content Creator's multi-agent runs and Publishing's posts (geek_workspaces, content_creator, geek_publishing), over
        // Dapper. Geek-Social-v2/plans/geekapi-methods-and-scheduler.md.
        services.AddScoped<GeekWorkspaceRepository>();
        services.AddScoped<IWorkspaceStore>(sp => sp.GetRequiredService<GeekWorkspaceRepository>());
        services.AddScoped<IOperatorWorkspaces>(sp => sp.GetRequiredService<GeekWorkspaceRepository>());
        services.AddScoped<IWorkspaceLogoStore, WorkspaceLogoRepository>();
        services.AddScoped<IWorkspaceMemberStore, WorkspaceMemberRepository>();
        services.AddScoped<IWorkspaceInviteStore, WorkspaceInviteRepository>();
        services.AddScoped<IAgencyPortalStore, AgencyPortalRepository>();
        services.AddScoped<IBrandBrainStore, BrandBrainRepository>();
        services.AddScoped<IBrandMonitorStore, BrandMonitorRepository>();
        services.AddScoped<IAccountRuleStore, AccountRuleRepository>();
        services.AddScoped<IMediaReferenceStore, MediaReferenceRepository>();
        // The Media Library's location and the record of each staged file. Geek-Social-v2/plans/media-library.md, 1a.
        services.AddScoped<IMediaLibraryStore, MediaLibraryRepository>();
        services.AddScoped<IStagedMediaStore, StagedMediaRepository>();
        services.AddScoped<IAgentRunStore, AgentRunRepository>();
        services.AddScoped<IAgentRunStepStore, AgentRunStepRepository>();
        services.AddScoped<AgentRunDraftRepository>();
        services.AddScoped<IAgentRunDraftStore>(sp => sp.GetRequiredService<AgentRunDraftRepository>());
        services.AddScoped<IDailyDraftStore>(sp => sp.GetRequiredService<AgentRunDraftRepository>());
        services.AddScoped<IDraftPublishStore>(sp => sp.GetRequiredService<AgentRunDraftRepository>());
        services.AddScoped<IDailyPostPlanStore, DailyPostPlanRepository>();
        services.AddScoped<ICtaStore, CtaRepository>();
        services.AddScoped<IProjectMarkStore, ProjectMarkRepository>();
        services.AddScoped<IPostStore, PostRepository>();
        services.AddScoped<IPostMetricsStore, PostMetricsRepository>();
        services.AddScoped<IPostSendingStore, PostSendingRepository>();
        services.AddScoped<ISocialAccountStore, SocialAccountRepository>();
        services.AddScoped<IConnectChoiceStore, ConnectChoiceRepository>();
        services.AddScoped<IDataProtectionKeyStore, DataProtectionKeyRepository>();
        services.AddScoped<IPublishingStepFailureStore, PublishingStepFailureRepository>();
        services.AddScoped<IPublishingMaintenanceStore, PublishingMaintenanceRepository>();
        services.AddScoped<DraftApprovalRepository>();
        services.AddScoped<IDraftApprovalStore>(sp => sp.GetRequiredService<DraftApprovalRepository>());
        services.AddScoped<IClientReviewLinkStore>(sp => sp.GetRequiredService<DraftApprovalRepository>());
        services.AddScoped<IYouTubeQuotaStore, YouTubeQuotaRepository>();
        services.AddScoped<IAnalyticsStore, AnalyticsRepository>();
        services.AddScoped<IInboxStore, InboxRepository>();
        services.AddScoped<IInboxTriageStore, InboxTriageRepository>();
        services.AddScoped<IListeningIdeasStore, ListeningIdeasRepository>();
        services.AddScoped<IStrategyReportStore, StrategyReportRepository>();
        services.AddScoped<ISmartQueueStore, SmartQueueRepository>();

        // Geek AEO v2 (geek_aeo), over Dapper.
        services.AddScoped<IAeoRepository, AeoRepository>();

        return services;
    }
}
