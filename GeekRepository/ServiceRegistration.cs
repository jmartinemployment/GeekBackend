using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using GeekApplication.Interfaces;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentWriterV3;
using GeekApplication.Interfaces.ContentWriterV4;
using GeekApplication.Interfaces.Social;
using GeekRepository.Infrastructure;
using GeekRepository.Repositories;
using GeekRepository.Repositories.Blog;
using GeekRepository.Repositories.Content;
using GeekRepository.Repositories.ContentCreator;
using GeekRepository.Repositories.ContentWriterV3;
using GeekRepository.Repositories.ContentWriterV4;
using GeekRepository.Repositories.Social;
using GeekRepository.Repositories.Crm;
using GeekApplication.Interfaces.Voice;
using GeekRepository.Repositories.Voice;
using GeekApplication.Interfaces.Repurposing;
using GeekRepository.Repositories.Repurposing;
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
        services.AddScoped<ICateringMenuStore, CateringMenuRepository>();
        services.AddScoped<ICateringJobStore, CateringJobRepository>();
        services.AddScoped<ICateringLedgerStore, CateringLedgerRepository>();
        services.AddScoped<ICateringProductionStore, CateringProductionRepository>();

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

        // Geek-Social-v2 (geek_repurposing): tenants, workflows, step logs and held posts for repo/repurposing/*, over Dapper.
        // Geek-Social-v2/plans/multi-agent-repurposing-and-uploader.md, Step 1.
        services.AddScoped<IRepurposingTenantStore, RepurposingTenantRepository>();
        services.AddScoped<IRepurposeWorkflowStore, RepurposeWorkflowRepository>();
        services.AddScoped<IWorkflowStepLogStore, WorkflowStepLogRepository>();
        services.AddScoped<IHeldPostStore, HeldPostRepository>();
        services.AddScoped<IHeldPostSendingStore, HeldPostSendingRepository>();
        services.AddScoped<ISocialAccountStore, SocialAccountRepository>();
        services.AddScoped<IConnectChoiceStore, ConnectChoiceRepository>();
        services.AddScoped<IRepurposingCtaStore, RepurposingCtaRepository>();

        return services;
    }
}
