using System.Text.Json.Serialization;
using DotNetEnv;
using GeekAPI.Auth;
using GeekAPI.Controllers;
using GeekAPI.Controllers.GeekCrawler.Hubs;
using GeekAPI.Controllers.Workflow.Hubs;
using GeekAPI.Extensions;
using GeekAPI.HttpClients;
using GeekAPI.Middleware;
using GeekAPI.Services;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Receptionist;
using GeekAPI.Services.Receptionist.Relay;
using GeekAPI.Services.Social;
using GeekAPI.Services.Visitors;
using GeekAPI.Services.Video;
using GeekAPI.Services.Voice;
using GeekAPI.Services.Voice.OwnerAuth;
using GeekAPI.Services.Workflow.Hosting;
using GeekAPI.Services.Workflow.Infrastructure;
using GeekApplication.Interfaces;
using GeekApplication.Interfaces.ContentWriterV3;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Tokens;

Env.TraversePath().Load();

var builder = WebApplication.CreateBuilder(args);

// Structured logs so the host can read a severity.
//
// The default console logger writes human-readable text to stdout, and Railway classifies by
// stream: stdout is info, stderr is error. So LogError(ex, ...) landed as an info line and never
// appeared under an error filter -- unhandled exceptions were being reported by the app and made
// invisible by the transport. JSON console emits the level as a field, which Railway parses.
builder.Logging.ClearProviders();
// One JSON line per entry with the rendered text in a top-level "message", which is what Railway's
// log search reads -- see RailwayConsoleFormatter for the day a search for "Grounding resolved"
// found nothing while the line was there.
builder.Logging.AddConsole(options => options.FormatterName = GeekAPI.Logging.RailwayConsoleFormatter.FormatterName);
builder.Logging.AddConsoleFormatter<GeekAPI.Logging.RailwayConsoleFormatter, Microsoft.Extensions.Logging.Console.ConsoleFormatterOptions>();

builder.Services.Configure<HostOptions>(options =>
{
    options.BackgroundServiceExceptionBehavior =
        BackgroundServiceExceptionBehavior.Ignore;
    if (GeekAPI.Services.ShutdownWindow.From(Environment.GetEnvironmentVariable) is { } window)
        options.ShutdownTimeout = window;
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
        | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddOpenApi();
builder.Services.AddControllers()
    // Workflow controllers live in this assembly (GeekAPI.Controllers.Workflow). JSON options
    // keep string enums + camelCase for parity with the prior Workflow/content-writer contract
    // GeekContentCreator already consumes.
    // GeekApiJsonOptions.Configure, not inline: a contract test that builds its own options
    // proves only that its copy agrees with itself.
    .AddJsonOptions(options => GeekAPI.GeekApiJsonOptions.Configure(options.JsonSerializerOptions));
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserContext, CurrentUserContext>();

var corsOrigins = CorsOriginParser.GetAllowedOrigins();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy
            .SetIsOriginAllowed(CorsOriginParser.IsOriginAllowed)
            .AllowAnyMethod()
            .AllowAnyHeader()
            .AllowCredentials());
    // VideoHub authenticates strictly via single-use ticket or X-API-Key (never cookies),
    // so browser clients connect with withCredentials: false from any platform or custom white-label origin.
    options.AddPolicy("VideoRealtimeHub", policy =>
        policy
            .AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader());
});

var repoUrl = Environment.GetEnvironmentVariable("REPO_URL") ?? "http://localhost:5050";
// GeekAPI proves who it is to GeekRepository with a token it signs on every request, and with nothing else: GeekRepository
// accepts no key (plans/credential-rotation-and-exposure-fix.md, Phase 2). An unset signing key stops the start.
var repositoryTokenSigner = GeekAPI.HttpClients.GeekRepositoryTokenSigner.FromEnvironment(TimeProvider.System);
builder.Services.AddSingleton(repositoryTokenSigner);
builder.Services.AddTransient<GeekAPI.HttpClients.GeekRepositoryTokenHandler>();

static SocketsHttpHandler CreateRepositorySocketsHandler() => new()
{
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
};

var repositoryClientBuilder = builder.Services.AddHttpClient("GeekRepository", client =>
{
    client.BaseAddress = new Uri(repoUrl);
    client.Timeout = TimeSpan.FromMinutes(5);
}).ConfigurePrimaryHttpMessageHandler(CreateRepositorySocketsHandler);
repositoryClientBuilder.AddHttpMessageHandler<GeekAPI.HttpClients.GeekRepositoryTokenHandler>();
repositoryClientBuilder.AddHttpMessageHandler<GeekAPI.Auth.CateringBusinessHeaderHandler>();

// Every server that calls GeekAPI with X-API-Key has a key of its own (GEEK_API_CALLERS, GEEK_API_KEY_<NAME>), and the shared
// GEEK_BACKEND_API_KEY is accepted only until the last caller has moved. A missing, malformed or shared key is a misconfiguration:
// a service that started anyway would answer 401 to every caller, or accept one key for two of them.
var apiKeyProblems = GeekAPI.Auth.ApiCallerKeys.Problems();
if (apiKeyProblems.Count > 0)
{
    throw new InvalidOperationException("API key configuration is invalid: " + string.Join(" ", apiKeyProblems));
}

builder.Services.AddHttpClient("GeekRepositoryInternal", client =>
{
    client.BaseAddress = new Uri(repoUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(CreateRepositorySocketsHandler)
  .AddHttpMessageHandler<GeekAPI.HttpClients.GeekRepositoryTokenHandler>();
builder.Services.AddVoiceOnboarding();

builder.Services.AddScoped<ICaseStudyRepository, HttpCaseStudyRepository>();
builder.Services.AddScoped<IDepartmentRepository, HttpDepartmentRepository>();
builder.Services.AddScoped<IUseCaseRepository, HttpUseCaseRepository>();
builder.Services.AddScoped<IBlogRepository, HttpBlogRepository>();
builder.Services.AddScoped<IWebPostRepository, HttpWebPostRepository>();
builder.Services.AddScoped<IAssetUploadService, NoOpAssetUploadService>();

// Content Writer V3: HTTP client proxy to GeekRepository
builder.Services.AddScoped(sp =>
{
    var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
    var httpClient = httpClientFactory.CreateClient("GeekRepository");
    var logger = sp.GetRequiredService<ILogger<HttpContentWriterV3Repository>>();
    return new HttpContentWriterV3Repository(httpClient, logger);
});

builder.Services.AddScoped(sp =>
{
    var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
    var httpClient = httpClientFactory.CreateClient("GeekRepository");
    var logger = sp.GetRequiredService<ILogger<HttpGccRepository>>();
    return new HttpGccRepository(httpClient, logger);
});
// The same scoped instance, seen through the narrow interface grounding depends on.
builder.Services.AddScoped<GeekAPI.HttpClients.IGccProjectReader>(sp =>
    sp.GetRequiredService<GeekAPI.HttpClients.HttpGccRepository>());
builder.Services.AddScoped<GeekAPI.HttpClients.IGccPartnerExtractionBank>(sp =>
    sp.GetRequiredService<GeekAPI.HttpClients.HttpGccRepository>());
// Who sees what in Content Creator: the person's own clients, and the ownerless ones for the operator (GccViewer). Asked of
// GeekRepository, which holds the one query for it; the operator is RepurposingRagAccess's setting.
builder.Services.AddScoped<GeekApplication.Interfaces.ContentCreator.IGccTenancy>(sp =>
    new GeekAPI.HttpClients.HttpGccTenancy(sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository")));
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccSight>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccGenerateService>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccTypedPassageReader>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccProjectSiteStructureReader>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccMustMentionBlockBuilder>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccDeclaredUrlValidator>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccPublisherPositionsReader>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccGroundingResolver>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccPublishedAddresses>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccGenerationCoordinator>();
// Asks the brief's Angle question of a partner's crawl. The same retrieval and selection the
// tool page uses, run early so "can this partner answer it" is known before a draft is paid for.
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccAngleQuoteProbe>();
// One prompt set per content type, resolved by registry -- see
// content-creator-v2/plans/prompts-per-content-type.md. Pillar, Blog and Tool, and the deck
// ("PDF / LinkedIn document", plans/enable-pdf.md), whose set is registered ahead of its writer:
// a type is written only when the generate service has a case for it and it is off the disabled list.
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.ContentTypes.IContentTypePrompts,
    GeekAPI.Services.ContentCreator.ContentTypes.PillarPrompts>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.ContentTypes.IContentTypePrompts,
    GeekAPI.Services.ContentCreator.ContentTypes.BlogPrompts>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.ContentTypes.IContentTypePrompts,
    GeekAPI.Services.ContentCreator.ContentTypes.ToolPrompts>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.ContentTypes.IContentTypePrompts,
    GeekAPI.Services.ContentCreator.ContentTypes.LinkedInDocumentPrompts>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.ContentTypes.IContentTypePromptRegistry,
    GeekAPI.Services.ContentCreator.ContentTypes.ContentTypePromptRegistry>();
builder.Services.AddSingleton<GeekAPI.Services.ContentCreator.GccGenerateNotifier>();
builder.Services.AddSingleton<GeekAPI.Services.ContentCreator.GccGenerateJobRunner>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccArtifactExportService>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccCompetitorAnalysisResolver>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccPublisherProfileResolver>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.GccKnownToolsResolver>();
// In-process job tracking for GccController's generate endpoints — a ConcurrentDictionary with no
// constructor dependencies, and never actually registered. GccController has therefore been
// unconstructable since GccJobStore was added to its constructor: every action on it, not only the
// ones that touch jobs, throws "Unable to resolve service for type GccJobStore" at the DI
// activation step, before any action code runs. That went unnoticed while nothing routed through
// GccController in a way anyone was exercising; consolidating the client routes onto it (this
// session, to fix a route-ambiguity 500) is what put a live path through it and surfaced this as a
// second 500 in production. AddSingleton to match ToolsGenerationJobStore, the sibling job store
// this comment on it already calls "same shape... one GeekAPI instance only": in-memory job state
// has to survive across requests within the process, so scoped or transient would silently lose it.
builder.Services.AddSingleton<GeekAPI.Services.ContentCreator.GccJobStore>();
// Project Generate runs are rows in GeekRepository (gcc_generate_jobs). On startup, every run still
// marked running was running in a process that no longer exists, and is failed as such.
builder.Services.AddHostedService<GeekAPI.Services.ContentCreator.GccInterruptedJobsOnStartup>();
// A partner's pages read into a structured record for its tool page, under a provider-enforced schema.
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.Generation.IGccSchemaConstrainedGenerator,
    GeekAPI.Services.ContentCreator.Generation.GccSchemaConstrainedGenerator>();
builder.Services.AddScoped<GeekAPI.Services.ContentCreator.Partner.GccPartnerExtractionService>();
// Every hub pushes over SignalR and addresses a user by the token's sub.
builder.Services.AddSignalR();
builder.Services.AddSingleton<Microsoft.AspNetCore.SignalR.IUserIdProvider, SubUserIdProvider>();
builder.Services.AddMemoryCache();
builder.Services.AddGeekCrawler(builder.Configuration, builder.Environment);
// Website visitors: the beacon's events, the intent mark and the 07:00 daily report build.
builder.Services.AddVisitors();
// GeekSocial: the store over repo/social/* and the token protector (GEEK_SOCIAL_ENCRYPTION_KEY).
builder.Services.AddSocialPersistence();
// GeekSocial's Listener (the Facebook webhook reader) and the orchestrator's intake.
builder.Services.AddSocialIntake();
// GeekSocial's agents: the Reviewer, Triage, the drafter and the post writer.
builder.Services.AddSocialAgents();
// GeekSocial's Connector, Sender, send step and the operator's actions behind api/social/*.
builder.Services.AddSocialSending();
// GeekSocial's Content screen over the Content Creator's services registered above.
builder.Services.AddSocialContent();
// Content Creator's multi-agent runs, the workspace and Publishing (Geek-Social-v2/plans/geekapi-methods-and-scheduler.md): their stores over repo/workspaces, repo/content-creator/* and repo/publishing/*.
GeekAPI.Services.ContentCreator.MultiAgent.MultiAgentServiceRegistration.AddMultiAgentRuns(builder.Services);
// The daily posts (Problem, Prize, News): one graphic for each of four places a day, waiting in the Planner for the operator's approval.
GeekAPI.Services.ContentCreator.DailyPosts.DailyPostRegistration.AddDailyPosts(builder.Services);
builder.Services.AddScoped<GeekAPI.Services.Rag.RagLibrary>();
// Geek-CRM: geek_crm on GeekRepository through repo/crm/* (docs/GEEK-CRM-DATA-MODEL.md).
builder.Services.AddScoped<GeekApplication.Interfaces.Crm.ICrmStore>(sp =>
    new GeekAPI.HttpClients.HttpCrmRepository(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCrmRepository>>()));
// A signed-in Geek-CRM user's tenant and role, from GeekRepository's tenant_users, kept for at most 60 seconds.
builder.Services.AddSingleton(sp =>
{
    var scopes = sp.GetRequiredService<IServiceScopeFactory>();
    return new GeekAPI.Auth.CrmMembershipCache(async (userId, ct) =>
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<GeekApplication.Interfaces.Crm.ICrmPlatformStore>().GetMembershipAsync(userId, ct);
    }, TimeProvider.System);
});
builder.Services.AddScoped<GeekApplication.Interfaces.Crm.ICrmPlatformStore>(sp =>
    new GeekAPI.HttpClients.HttpCrmRepository(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCrmRepository>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Crm.ICrmWorkStore>(sp =>
    new GeekAPI.HttpClients.HttpCrmRepository(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCrmRepository>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringBusinessStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringBusinessStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringBusinessStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringFileStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringFileStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringFileStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringMenuStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringMenuStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringMenuStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringJobStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringJobStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringJobStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringLedgerStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringLedgerStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringLedgerStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringBooksEventStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringBooksEventStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringBooksEventStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringEmailStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringEmailStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringEmailStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringFrameStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringFrameStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringFrameStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringProductionStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringProductionStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringProductionStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringOperationsStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringOperationsStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringOperationsStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringPortalStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringPortalStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringPortalStore>>()));
builder.Services.AddScoped<GeekApplication.Interfaces.Catering.ICateringSupplierStore>(sp =>
    new GeekAPI.HttpClients.HttpCateringSupplierStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpCateringSupplierStore>>()));
builder.Services.AddHttpClient(nameof(GeekAPI.Services.Catering.HttpApiEdiSupplierConnector), client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddScoped<GeekAPI.Services.Catering.ISupplierConnector, GeekAPI.Services.Catering.EmailAndCsvPoConnector>();
builder.Services.AddScoped<GeekAPI.Services.Catering.ISupplierConnector, GeekAPI.Services.Catering.HttpApiEdiSupplierConnector>();
builder.Services.AddScoped<GeekAPI.Services.Catering.CateringDocumentIssuer>();
// Geek-Cater live screens (P1.4): single-use hub tickets and the per-business event fan-out on GeekAPI's SignalR.
builder.Services.AddSingleton<GeekAPI.Services.Catering.CateringLiveTickets>();
builder.Services.AddSingleton<GeekAPI.Services.Catering.CateringLiveEvents>();
// Geek-Cater files (P1.5): one S3-compatible bucket GeekAPI owns, a prefix per business, signed links only. Unset settings leave the
// file routes answering 503 rather than stopping GeekAPI.
builder.Services.AddSingleton(sp => new GeekAPI.Services.Catering.CateringFileStorage(
    GeekApplication.Storage.CateringStorageSettings.FromEnvironment(), sp.GetRequiredService<TimeProvider>()));
// Geek-Accounting (AccountGo), reached over its HTTP API. Unset GEEK_ACCOUNTING_URL and CLIENT_SECRET_GEEKCATER leave it disconnected; the routes then say so.
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(builder.Services, TimeProvider.System);
builder.Services.AddSingleton(GeekAPI.HttpClients.AccountGoSettings.FromEnvironment());
// P2.1: GeekAPI reaches Geek-Accounting as the geek-cater machine client; each business only its granted workspace.
builder.Services.AddHttpClient(nameof(GeekAPI.HttpClients.AccountGoMachineToken), client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<GeekAPI.HttpClients.AccountGoMachineToken>();
builder.Services.AddHttpClient<GeekApplication.Interfaces.Catering.IAccountGoBooks, GeekAPI.HttpClients.HttpAccountGoBooks>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddHttpClient<GeekAPI.HttpClients.HttpAccountGoConnections>(client => client.Timeout = TimeSpan.FromSeconds(30));
// Track P3: Geek-POS, the payments service, reached as the geek-cater machine client with pos.charge. Unset GEEK_POS_URL leaves payments
// "not set up" rather than stopping GeekAPI; GEEK_POS_WEBHOOK_SECRET verifies the events Geek-POS sends.
builder.Services.AddSingleton(GeekAPI.HttpClients.GeekPosSettings.FromEnvironment());
// Track P4: catering mail through the Resend sender, from CATERING_EMAIL_DOMAIN under each business's name.
builder.Services.AddSingleton(GeekAPI.Services.Catering.CateringEmailSettings.FromEnvironment());
builder.Services.AddScoped<GeekAPI.Services.Catering.CateringMailer>();
builder.Services.AddScoped<GeekAPI.Services.Catering.CateringPortalProvisioner>();
builder.Services.AddScoped<GeekAPI.Services.Catering.CateringPortalAliasService>();
builder.Services.AddScoped<GeekAPI.Services.Catering.CateringStorefrontCheckout>();
builder.Services.AddScoped<GeekAPI.Services.Catering.CateringProposalEvents>();
builder.Services.AddHttpClient(nameof(GeekAPI.HttpClients.GeekPosMachineToken), client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<GeekAPI.HttpClients.GeekPosMachineToken>();
builder.Services.AddHttpClient<GeekAPI.HttpClients.IGeekPos, GeekAPI.HttpClients.HttpGeekPos>(client => client.Timeout = TimeSpan.FromSeconds(30));
// P2.2: Geek-Accounting's events arrive signed with each business's own subscription secret, sealed with CATERING_SECRETS_KEY.
builder.Services.AddSingleton(GeekAPI.Services.Catering.CateringSecretProtector.FromEnvironment());
builder.Services.AddScoped<GeekAPI.Services.Catering.CateringBooksService>();
builder.Services.AddScoped<GeekAPI.Services.Catering.CateringCustomers>();
builder.Services.AddScoped<GeekAPI.Services.Catering.CateringDeposits>();
builder.Services.AddScoped<GeekAPI.Services.Catering.CateringNotifications>();
builder.Services.AddVideoServices();
// The voice AI behind the consent step: GeekAPI's configured default LLM provider (LlmProviders__DefaultProvider), no default.
builder.Services.AddReceptionistRelay();

// GeekOAuth-issued JWT bearer. Originally added only so the v2 realtime hub could require
// [Authorize] (ApiKeyMiddleware's header-based auth can't run over a WebSocket upgrade) — routes
// reached through ApiKeyMiddleware still authenticate exactly as they did before this existed.
// It is no longer only that: every Content Creator project, client, task, time and deliverable
// route now authenticates through this same scheme via content-creator.manage, ahead of
// ApiKeyMiddleware in the pipeline (UseAuthorization() runs first and short-circuits on failure).
//
// Was read only for the v2 hub, and registration of the JWT scheme plus every policy on it —
// content-creator.manage included — lived inside `if (!string.IsNullOrWhiteSpace(...))`. That
// coupling stopped being correct the moment ManagePolicy became the thing guarding real project,
// client and billing routes rather than an auxiliary hub feature: if this variable were ever
// unset, the hub would degrade (the old comment said so), but content-creator.manage would not
// exist as a registered policy at all, and every route carrying [Authorize(Policy = ManagePolicy)]
// would throw InvalidOperationException — "policy not found" — on first request. That is a 500
// that looks like an unrelated crash, not a clean refusal, and would have shipped silently until
// someone hit it.
//
// Required: GeekAPI refuses to start without it rather than
// exposing billing-adjacent routes a policy that does not exist.
var gccV2HubAuthority = (Environment.GetEnvironmentVariable("GEEK_OAUTH_AUTHORITY")
    ?? Environment.GetEnvironmentVariable("AUTH_SERVER_URL")
    ?? string.Empty).Trim().TrimEnd('/');
if (string.IsNullOrWhiteSpace(gccV2HubAuthority))
{
    throw new InvalidOperationException(
        "GEEK_OAUTH_AUTHORITY (or AUTH_SERVER_URL) is not set. It authenticates every Content "
        + "Creator project, client, task, time and deliverable route via content-creator.manage, "
        + "and GeekAPI will not start without an authority to validate those tokens against.");
}

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = gccV2HubAuthority;
        options.RequireHttpsMetadata = !gccV2HubAuthority.Contains("localhost", StringComparison.OrdinalIgnoreCase);
        // Inbound claims keep the names the token uses. Mapped, "sub" arrives renamed to the
        // long WS-Federation nameidentifier URI — which made NameClaimType = "sub" above find
        // nothing — and "scope" is not reliably carried through either. Every reader in this
        // service already looks for both spellings (ClaimsExtensions, CurrentUserContext, the
        // hub user-id providers), so turning mapping off costs nothing and makes the scope
        // claim readable by the policy below.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = false,
            ValidateLifetime = true,
            NameClaimType = "sub",
            ClockSkew = TimeSpan.FromMinutes(1),
        };
        JwtHubQueryToken.AcceptAccessTokenFromQuery(options);
    })
    // Geek-Receptionist's owner tokens: its own issuer and key, never the default scheme, read only on a route that names it.
    .AddReceptionistBearer()
    // External Geek-Crawler-v2 worker service key auth for /hubs/geek-crawler-realtime WakeCrawlSchedule.
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, GeekAPI.Auth.CrawlerApiKeyAuthHandler>(
        GeekAPI.Auth.CrawlerApiKeyAuthHandler.SchemeName,
        _ => { });

builder.Services.AddAuthorizationBuilder()
    // Content Creator's project, client and billing rows. GeekOAuth is shared across Geek
    // apps, so holding a valid token is not evidence of anything in particular — the scope is
    // what says this caller was granted this data.
    //
    // The claim arrives as one space-delimited string ("openid profile content-creator.manage"),
    // so an exact-match RequireClaim would never match it. Split, then look for the member.
    .AddPolicy(GeekAPI.Auth.ContentCreatorAuthConstants.ManagePolicy, policy =>
    {
        policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context =>
            context.User.Claims.Any(static claim =>
                (claim.Type is "scope" or "scp")
                && claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Contains(GeekAPI.Auth.ContentCreatorAuthConstants.ManageScope, StringComparer.Ordinal)));
    })
    // GeekSocial's accounts, inbox, posting and audit, and its hub. Same reading of the scope claim.
    .AddPolicy(GeekAPI.Auth.GeekSocialAuthConstants.ManagePolicy, policy =>
    {
        policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context =>
            context.User.Claims.Any(static claim =>
                (claim.Type is "scope" or "scp")
                && claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Contains(GeekAPI.Auth.GeekSocialAuthConstants.ManageScope, StringComparer.Ordinal)));
    })
    // Publishing's routes and hub (api/publishing/*, /hubs/publishing): Geek-Social-v2's scope. Same reading of the scope claim.
    .AddPolicy(GeekAPI.Auth.PublishingAuthConstants.ManagePolicy, policy =>
    {
        policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context =>
            context.User.Claims.Any(static claim =>
                (claim.Type is "scope" or "scp")
                && claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Contains(GeekAPI.Auth.PublishingAuthConstants.ManageScope, StringComparer.Ordinal)));
    })
    // Content Creator's multi-agent methods, the workspace and JoinAgentRuns: Content Creator's scope or Geek-Social-v2's, since both
    // apps are clients of them. Same reading of the scope claim.
    .AddPolicy(GeekAPI.Auth.MultiAgentAuthConstants.ManagePolicy, policy =>
    {
        policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context => GeekAPI.Auth.MultiAgentAuthConstants.Allows(context.User));
    })
    // Geek-Video's routes (/api/geek-video/*): Geek-Video's own scope, Content Creator's scope, or Geek-Social-v2's.
    .AddPolicy(GeekAPI.Auth.VideoAuthConstants.ManagePolicy, policy =>
    {
        policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context => GeekAPI.Auth.VideoAuthConstants.Allows(context.User));
    })
    // Geek-Cater's role scopes + platform SuperUser policy.
    .AddPolicy(GeekAPI.Auth.CateringAuthConstants.SuperUserPolicy, policy =>
    {
        policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context => GeekAPI.Auth.CateringMemberships.IsSuperUser(context.User));
    })
    .AddPolicy(GeekAPI.Auth.CateringAuthConstants.AdminPolicy, policy => CateringPolicy(policy, GeekAPI.Auth.CateringAuthConstants.AdminScope))
    .AddPolicy(GeekAPI.Auth.CateringAuthConstants.SalesPolicy, policy => CateringPolicy(policy, GeekAPI.Auth.CateringAuthConstants.SalesScope))
    .AddPolicy(GeekAPI.Auth.CateringAuthConstants.KitchenPolicy, policy => CateringPolicy(policy, GeekAPI.Auth.CateringAuthConstants.KitchenScope))
    .AddPolicy(GeekAPI.Auth.CateringAuthConstants.DriverPolicy, policy => CateringPolicy(policy, GeekAPI.Auth.CateringAuthConstants.DriverScope))
    .AddPolicy(GeekAPI.Auth.CateringAuthConstants.ClientPolicy, policy => CateringPolicy(policy, GeekAPI.Auth.CateringAuthConstants.ClientScope))
    .AddPolicy(GeekAPI.Auth.CateringAuthConstants.SalesOrKitchenPolicy, policy => CateringPolicy(policy,
        GeekAPI.Auth.CateringAuthConstants.SalesScope, GeekAPI.Auth.CateringAuthConstants.KitchenScope))
    .AddPolicy(GeekAPI.Auth.CateringAuthConstants.KitchenOrDriverPolicy, policy => CateringPolicy(policy,
        GeekAPI.Auth.CateringAuthConstants.KitchenScope, GeekAPI.Auth.CateringAuthConstants.DriverScope))
    .AddPolicy(GeekAPI.Auth.CateringAuthConstants.AnyStaffPolicy, policy => CateringPolicy(policy,
        GeekAPI.Auth.CateringAuthConstants.SalesScope, GeekAPI.Auth.CateringAuthConstants.KitchenScope, GeekAPI.Auth.CateringAuthConstants.DriverScope))
    .AddPolicy(GeekAPI.Auth.AeoAuthConstants.OperatorPolicy, policy =>
    {
        policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context =>
            GeekAPI.Auth.AeoAuthConstants.IsOperatorOrAdmin(context.User) &&
            GeekAPI.Auth.AeoAuthConstants.GetOwnerUserId(context.User) is not null);
    });

static void CateringPolicy(Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder policy, params string[] scopes)
{
    policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
    policy.RequireAuthenticatedUser();
    policy.AddRequirements(new GeekAPI.Auth.CateringScopeRequirement(scopes));
}
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<GeekAPI.Auth.CateringBusinessContext>();
builder.Services.AddScoped<GeekAPI.Auth.ICateringBusinessContext>(sp => sp.GetRequiredService<GeekAPI.Auth.CateringBusinessContext>());
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, GeekAPI.Auth.CateringScopeHandler>();
builder.Services.AddTransient<GeekAPI.Auth.CateringBusinessHeaderHandler>();

var geekCrawlerRagUrl = (Environment.GetEnvironmentVariable("GEEK_CRAWLER_RAG_URL") ?? "").Trim().TrimEnd('/');
var geekCrawlerRagApiKey = (Environment.GetEnvironmentVariable("GEEK_CRAWLER_RAG_API_KEY") ?? "").Trim();
builder.Services.AddHttpClient<GeekAPI.Services.GeekCrawler.IGeekCrawlerRagClient, GeekAPI.Services.GeekCrawler.HttpGeekCrawlerRagClient>(client =>
{
    if (!string.IsNullOrWhiteSpace(geekCrawlerRagUrl))
    {
        client.BaseAddress = new Uri(geekCrawlerRagUrl + "/");
        // Citeable generate (retrieve + o3 draft) can exceed 2m; keep index/query under same client.
        client.Timeout = TimeSpan.FromMinutes(6);
    }

    if (!string.IsNullOrWhiteSpace(geekCrawlerRagApiKey))
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", geekCrawlerRagApiKey);
});

var imageGeneratorBaseUrl =
    Environment.GetEnvironmentVariable("IMAGE_GENERATOR_BASE_URL")
    ?? "https://geek-image-generator.geekatyourspot.com";
builder.Services.AddTransient<GeekAPI.Services.Auth.GeekOAuthTokenHandler>();
builder.Services.AddHttpClient<GeekAPI.Services.Gcw.HttpImageGeneratorClient>(client =>
{
    client.BaseAddress = new Uri(imageGeneratorBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromMinutes(3);
})
    // /api/generate spends money with paid providers, so it authenticates every caller. The
    // handler attaches a client-credentials token, keeping HttpImageGeneratorClient unaware of it.
    .AddHttpMessageHandler<GeekAPI.Services.Auth.GeekOAuthTokenHandler>();

// Geek-Cater memberships live in GeekOAuth: after creating a business, GeekAPI records its creator there as the geekapi machine client.
builder.Services.AddHttpClient<GeekAPI.HttpClients.IGeekOAuthCateringMemberships, GeekAPI.HttpClients.HttpGeekOAuthCateringMemberships>(client =>
{
    client.BaseAddress = new Uri((builder.Configuration["AUTH_URL"] ?? "https://auth.geekatyourspot.com").TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(15);
})
    .AddHttpMessageHandler<GeekAPI.Services.Auth.GeekOAuthTokenHandler>();

builder.Services.AddScoped<DepartmentContentService>();

// AI Readiness & ROI Assessment: GeekRepository HTTP store + 3-part Resend email sequence.
builder.Services.AddScoped<GeekApplication.Interfaces.Assessment.IAssessmentStore>(sp =>
    new GeekAPI.HttpClients.HttpAssessmentStore(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
        sp.GetRequiredService<ILogger<GeekAPI.HttpClients.HttpAssessmentStore>>()));
builder.Services.AddScoped<GeekAPI.Services.Assessment.AssessmentEmailSequenceService>();

// Workflow (GeekAPI-owned): persistence reuses the "GeekRepository" named HttpClient already
// configured above (the signed GeekAPI token already attached). See GeekBackend/AGENTS.md § Service topology
// and the content-writer "copy, never reuse" rule.
builder.Services.AddWorkflow(builder.Configuration,
    sp => new GeekRepositoryPersistenceStore(
        sp.GetRequiredService<IHttpClientFactory>(),
        sp.GetRequiredService<ILogger<GeekRepositoryPersistenceStore>>()));

// Geek-AEO: isolated geek_aeo repository client, engine collectors, discovery, auditor, and sweep worker.
builder.Services.AddHttpClient("aeo-audit", client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("GeekAeoAuditor/1.0 (+https://geekatyourspot.com)");
});
builder.Services.AddScoped<GeekApplication.Interfaces.Aeo.IAeoRepository, GeekAPI.HttpClients.Repo.Aeo.AeoRepoClient>();
builder.Services.AddScoped<GeekApplication.Interfaces.Aeo.IAeoEngineCollector, GeekAPI.Services.Aeo.Collectors.OpenAiAeoCollector>();
builder.Services.AddScoped<GeekApplication.Interfaces.Aeo.IAeoEngineCollector, GeekAPI.Services.Aeo.Collectors.GeminiAeoCollector>();
builder.Services.AddScoped<GeekApplication.Interfaces.Aeo.IAeoEngineCollector, GeekAPI.Services.Aeo.Collectors.ClaudeAeoCollector>();
builder.Services.AddScoped<GeekApplication.Interfaces.Aeo.IAeoEngineCollector, GeekAPI.Services.Aeo.Collectors.PerplexityAeoCollector>();
builder.Services.AddScoped<GeekAPI.Services.Aeo.AeoQuestionDiscoveryService>();
builder.Services.AddScoped<GeekAPI.Services.Aeo.AeoSiteAuditorService>();
builder.Services.AddSingleton<GeekAPI.Services.Aeo.AeoSweepWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GeekAPI.Services.Aeo.AeoSweepWorker>());

var app = builder.Build();

app.UseForwardedHeaders();
app.UseMiddleware<SecurityHeadersMiddleware>();

app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        app.Logger.LogError(
            ex,
            "Unhandled exception for {Method} {Path} (traceId {TraceId})",
            context.Request.Method,
            context.Request.Path,
            context.TraceIdentifier);

        // Rethrowing left Kestrel to answer with an empty 500. Three crawls -- acumatica 752 pages,
        // avalara 255, parseur 185 -- were purged on exactly that: the crawler recorded the whole of
        // what it was told, "→ 500: ", and the only machine that still had the pages had nothing to
        // act on. See UnhandledExceptionResponse. The request still fails and nothing is retried or
        // substituted; it is only described.
        if (context.Response.HasStarted)
        {
            // Headers are already on the wire, so the body cannot be replaced. Rethrow and let the
            // connection abort -- writing a second status here would produce a response that is
            // neither the handler's nor this one's.
            throw;
        }

        var status = UnhandledExceptionResponse.StatusFor(ex);
        context.Response.Clear();
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(
            UnhandledExceptionResponse.BodyFor(
                ex,
                context.TraceIdentifier,
                status,
                includeDetail: !app.Environment.IsProduction()));
    }
});

app.Logger.LogInformation("CORS origins: {Origins}", string.Join(", ", corsOrigins));

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

if (app.Environment.IsProduction())
    app.UseHttpsRedirection();

app.UseCors();

// gccV2HubAuthority is guaranteed non-empty here — GeekAPI already refused to start otherwise —
// so this runs unconditionally. UseAuthorization() sits ahead of ApiKeyMiddleware: a request to a
// [Authorize(Policy = ManagePolicy)] route is accepted or refused here, before ApiKeyMiddleware
// gets a turn. Every route ApiKeyMiddleware still owns (nothing under this policy) keeps
// authenticating exactly as it always did.
app.UseAuthentication();
app.UseAuthorization();

app.UseMiddleware<LegacyAuthRetiredMiddleware>();
// ConversationRelay's WebSocket for a tenant's calls (TenantCallController).
app.UseWebSockets();
app.UseMiddleware<ApiKeyMiddleware>();
// After ApiKeyMiddleware: the limiter keys on the visitor address the portal forwards, which is believed only once the key is verified.
// Geek-Receptionist's signup routes and owner sign-in carry the caps (OnboardingRateLimit); nothing else is limited here.
app.UseRateLimiter();
app.MapControllers();

app.MapHub<GeekCrawlerRealtimeHub>("/hubs/geek-crawler-realtime");
app.MapHub<WorkflowRealtimeHub>("/hubs/workflow-realtime");
app.MapHub<GeekAPI.Controllers.Social.Hubs.SocialRealtimeHub>("/hubs/social-realtime");
app.MapHub<GeekAPI.Controllers.Aeo.Hubs.AeoRealtimeHub>(GeekAPI.Controllers.Aeo.Hubs.AeoRealtimeHub.Path);
// Publishing's hub closes a connection when its token expires, so none outlives the sign-in it was opened with.
app.MapHub<GeekAPI.Controllers.Publishing.Hubs.PublishingHub>(GeekAPI.Controllers.Publishing.Hubs.PublishingHub.Path,
    options => options.CloseOnAuthenticationExpiration = true);

// Geek-Cater's live screens: WebSockets or Server-Sent Events only. Long polling is off, so no client ever polls.
app.MapHub<GeekAPI.Controllers.Catering.Hubs.CateringHub>(GeekAPI.Controllers.Catering.Hubs.CateringHub.Path,
    options => options.Transports =
        Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets | Microsoft.AspNetCore.Http.Connections.HttpTransportType.ServerSentEvents);

// Geek-Video's live screens and render worker: WebSockets or Server-Sent Events only. Long polling is off, so nothing polls.
app.MapHub<GeekAPI.Controllers.Video.Hubs.VideoHub>(GeekAPI.Controllers.Video.Hubs.VideoHub.Path,
    options => options.Transports = HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents)
    .RequireCors("VideoRealtimeHub");

// Workflow: loads persisted projects/clients from GeekRepository at startup.
await app.HydrateWorkflowAsync();

var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
app.Run($"http://0.0.0.0:{port}");

public partial class Program;
