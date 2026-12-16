using DotNetEnv;
using GeekRepository;
using GeekRepository.Data;
using GeekRepository.Auth;
using GeekRepository.Extensions;
using GeekRepository.Infrastructure;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

Env.TraversePath().Load();

var builder = WebApplication.CreateBuilder(args);
var startupLogger = LoggerFactory.Create(logging => logging.AddSimpleConsole()).CreateLogger("Startup");

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        // BsonValue must be written as plain JSON. Reflecting over it hits typed accessors that
        // throw, which kills serialisation after a 200 and a partial body are already on the wire.
        options.JsonSerializerOptions.Converters.Add(new GeekRepository.Serialization.BsonValueJsonConverter());
    });

var rawDatabaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
if (string.IsNullOrWhiteSpace(rawDatabaseUrl))
    startupLogger.LogWarning("DATABASE_URL is not set. Repository service will start, but all data operations will fail.");

var connectionString = NormalizeConnectionString(rawDatabaseUrl ?? string.Empty);

builder.Services.AddDbContext<AppDbContext>(options => options
    .UseNpgsql(connectionString)
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// No SeoDbContext, and no GEEK_SEO_DATABASE_URL. Geek-SEO was never an authorized service
// (Jeff, 2026-09-29) and remains on disk only as a source to copy from later, never to be
// project-referenced or called from here -- the same "copy, never reuse" rule AGENTS.md already
// applies to the content-writer repos. Its 27 controllers, 26 repositories, SeoDataRegistration
// and the GeekSa2Read library went with it.

// Google Tag Manager account store (geek_gtm). Its own product, its own schema -- it used to
// borrow SeoDbContext and the geek_seo schema, which is why it broke when the unauthorized
// Geek-SEO layer was deleted. No MigrationsHistoryTable: geek_gtm is created and maintained by
// Migrations/Sql/0041_geek_gtm_schema.sql, the same way geek_blog is.
builder.Services.AddDbContext<GeekRepository.Data.GtmDbContext>(options => options
    .UseNpgsql(connectionString)
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// Standalone context for WebPost content — entirely separate from AppDbContext/geek_blog,
// maps only to public.web_posts. Same physical database, isolated schema/table.
builder.Services.AddDbContext<GeekRepository.Data.ContentWriterDbContext>(options => options
    .UseNpgsql(connectionString)
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// ContentWriterV3: Templates and Documents
builder.Services.AddDbContext<GeekRepository.Data.ContentWriterV3DbContext>(options => options
    .UseNpgsql(connectionString, npgsql =>
        npgsql.MigrationsHistoryTable(
            "content_writer_v3_ef_migrations_history",
            "content_writer_v3"))
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// ContentWriterV4: standalone Jasper-style generation product — new schema, shares no code with V3
builder.Services.AddDbContext<GeekRepository.Data.ContentWriterV4DbContext>(options => options
    .UseNpgsql(connectionString, npgsql =>
        npgsql.MigrationsHistoryTable(
            "content_writer_v4_ef_migrations_history",
            "content_writer_v4"))
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// ContentWriterV2: generic JSON-blob persistence store for the separate .NET content-writer-v2
// product's own IPersistenceStore — one table, arbitrary caller-chosen collections.
builder.Services.AddDbContext<GeekRepository.Data.ContentWriterV2DbContext>(options => options
    .UseNpgsql(connectionString, npgsql =>
        npgsql.MigrationsHistoryTable(
            "content_writer_v2_ef_migrations_history",
            "content_writer_v2"))
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// Geek Content Creator: standalone product — new schema, no shared code with ContentWriterV3/V4.
builder.Services.AddDbContext<GeekRepository.Data.ContentCreatorDbContext>(options => options
    .UseNpgsql(connectionString, npgsql =>
        npgsql.MigrationsHistoryTable(
            "content_creator_ef_migrations_history",
            "content_creator"))
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

builder.Services.AddDbContext<GeekRepository.Data.ContentCreatorV2DbContext>(options => options
    .UseNpgsql(connectionString, npgsql =>
        npgsql.MigrationsHistoryTable(
            "content_creator_v2_ef_migrations_history",
            "content_creator_v2"))
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// Website visitors (geek_visitors): geekatyourspot.com's visit records, served to GeekAPI through
// repo/visitors/*. A schema in this database, not a second Mongo: Mongo is the crawl store only
// (AGENTS.md, Jeff 2026-10-26). No MigrationsHistoryTable: geek_visitors is created and
// maintained by Migrations/Sql/0042_geek_visitors_schema.sql, the same way geek_gtm is. Split
// queries, because a session is read with its pages and their clicks.
builder.Services.AddDbContext<GeekRepository.Data.VisitorsDbContext>(options => options
    .UseNpgsql(connectionString, npgsql =>
        npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery))
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// GeekSocial (geek_social): the connected social accounts, the posts the agent published, the
// engagement events that came back, the reply drafts and the audit trail, served to GeekAPI
// through repo/social/*. A schema in this database, not a second Mongo (AGENTS.md, Jeff
// 2026-10-26). No MigrationsHistoryTable: geek_social is created and maintained by
// Migrations/Sql/0043_geek_social_schema.sql, the same way geek_visitors is.
builder.Services.AddDbContext<GeekRepository.Data.SocialDbContext>(options => options
    .UseNpgsql(connectionString)
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// Geek-CRM (geek_crm): participants, contact points, deals and activities, served to GeekAPI through
// repo/crm/*. Created and maintained by Migrations/Sql/0050_geek_crm_schema.sql (docs/GEEK-CRM-DATA-MODEL.md).
builder.Services.AddDbContext<GeekRepository.Data.CrmDbContext>(options => options
    .UseNpgsql(connectionString)
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// OrderStack Catering (geek_catering): locations and menu items, served to GeekAPI through
// repo/catering/*. Created by Migrations/Sql/0103_geek_catering_schema.sql. No EF migrations.
// Tenant-scoped (0148_geek_catering_tenancy.sql): the middleware reads X-Catering-Business into the scoped tenant, the
// context filters and stamps by it, and the interceptor gives each connection its role and app.business_id for Postgres RLS.
builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.CateringTenant>();
builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.ICateringTenant>(sp =>
    sp.GetRequiredService<GeekRepository.Infrastructure.Catering.CateringTenant>());
// Geek-Cater's durable scheduler (0150, P1.4): steps stored with the change that made them known, run by one worker that sleeps
// until the earliest one and wakes on pg_notify.
builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.ICateringScheduler, GeekRepository.Infrastructure.Catering.CateringScheduler>();
builder.Services.AddHostedService<GeekRepository.Infrastructure.Catering.CateringSchedulerWorker>();
// P1.5 retention: one scheduled step per proof photo or signature deletes it from the files bucket when its business's period ends.
builder.Services.AddHttpClient(nameof(GeekRepository.Infrastructure.Catering.CateringFileExpiryHandler));
builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.ICateringScheduledJobHandler, GeekRepository.Infrastructure.Catering.CateringFileExpiryHandler>();
// 1.3: a recorded proof schedules the job's completion for the start of the next local day.
builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.ICateringScheduledJobHandler, GeekRepository.Infrastructure.Catering.CateringJobCompletionHandler>();
// 4.8: an installment's due moment asks GeekAPI to refresh Today (GEEK_API_URL, GEEK_API_KEY).
builder.Services.AddHttpClient(nameof(GeekRepository.Infrastructure.Catering.CateringInstallmentDueHandler));
builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.ICateringScheduledJobHandler, GeekRepository.Infrastructure.Catering.CateringInstallmentDueHandler>();
// Sprint 7.5 and 7.7: a task's due day and a quote's follow-up day refresh Today when they come.
builder.Services.AddHttpClient(nameof(GeekRepository.Infrastructure.Catering.CateringFollowUpDueHandler));
builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.ICateringScheduledJobHandler, GeekRepository.Infrastructure.Catering.CateringFollowUpDueHandler>();
builder.Services.AddHttpClient(nameof(GeekRepository.Infrastructure.Catering.CateringTaskDueHandler));
builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.ICateringScheduledJobHandler, GeekRepository.Infrastructure.Catering.CateringTaskDueHandler>();
builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.ICateringScheduledJobHandler, GeekRepository.Infrastructure.Catering.CateringStorefrontHoldHandler>();
// Sprint 10.3: a standing order's next occurrence.
builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.ICateringScheduledJobHandler, GeekRepository.Repositories.Catering.CateringStandingOrderHandler>();
// Automated HACCP/event reminders (0195): zero polling, event-driven scheduled_jobs.
builder.Services.AddHttpClient(nameof(GeekRepository.Infrastructure.Catering.CateringReminderHandler));
foreach (var reminderKind in GeekRepository.Infrastructure.Catering.CateringReminders.AllKinds)
{
    var kind = reminderKind;
    builder.Services.AddScoped<GeekRepository.Infrastructure.Catering.ICateringScheduledJobHandler>(sp =>
        new GeekRepository.Infrastructure.Catering.CateringReminderHandler(
            kind,
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<ILogger<GeekRepository.Infrastructure.Catering.CateringReminderHandler>>()));
}
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(builder.Services, TimeProvider.System);
builder.Services.AddDbContext<GeekRepository.Data.CateringDbContext>(options => options
    .UseNpgsql(connectionString)
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// Geek-Video (geek_video): white-label video brands, projects, storyboards, shorts, and render jobs, served to GeekAPI
// through repo/video/*. Created by Migrations/Sql/0152_geek_video_schema.sql. No EF migrations.
// Tenant-scoped (0152): VideoTenantMiddleware reads X-Video-Workspace, runs SET LOCAL ROLE geek_video_app and
// set_config('app.workspace_id', .., true), and permits public host lookup + worker SECURITY DEFINER routes.
builder.Services.AddScoped<GeekRepository.Infrastructure.Video.VideoTenant>();
builder.Services.AddScoped<GeekRepository.Infrastructure.Video.IVideoTenant>(sp =>
    sp.GetRequiredService<GeekRepository.Infrastructure.Video.VideoTenant>());
builder.Services.AddDbContext<GeekRepository.Data.VideoDbContext>(options => options
    .UseNpgsql(connectionString)
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// News (news): the aggregator's discovery and delivery state, served to GeekAPI's api/news proxy through repo/news/*.
// Created by Migrations/Sql/0118_news_schema.sql. No EF migrations and no MigrationsHistoryTable, the same as geek_gtm.
builder.Services.AddDbContext<GeekRepository.Data.NewsDbContext>(options => options
    .UseNpgsql(connectionString)
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

// AI Readiness & ROI Assessment (geek_assessment): submissions, offers, prompt templates, and email deliveries,
// served to GeekAPI through repo/assessment/*. Created by Migrations/Sql/0198_geek_assessment.sql. No EF migrations.
builder.Services.AddDbContext<GeekRepository.Data.AssessmentDbContext>(options => options
    .UseNpgsql(connectionString)
    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));
builder.Services.AddScoped<GeekApplication.Interfaces.Assessment.IAssessmentStore, GeekRepository.Repositories.Assessment.AssessmentRepository>();

builder.Services.AddGeekRepository(connectionString);
builder.Services.AddGeekRepositoryAuth();
builder.Services.AddExceptionHandler<GeekRepository.Infrastructure.DbUpdateConcurrencyExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.AddHostedService<SqlMigrationRunner>();
// Counts the connected accounts once after the start (read only), so the log says what the stores hold.
builder.Services.AddHostedService<ConnectedAccountsStartReport>();

var app = builder.Build();

await ApplyPendingMigrationsAsync(app, startupLogger);
await ApplyContentWriterMigrationsAsync(app, startupLogger);
await ApplyContentWriterV3MigrationsAsync(app, startupLogger);
await ApplyContentWriterV4MigrationsAsync(app, startupLogger);
await ApplyContentWriterV2MigrationsAsync(app, startupLogger);
await ApplyContentCreatorMigrationsAsync(app, startupLogger);
await ApplyContentCreatorV2MigrationsAsync(app, startupLogger);
await EnsureGeekCrawlerMongoIndexesAsync(app, startupLogger);

app.UseExceptionHandler();
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (DbUpdateConcurrencyException)
    {
        throw; // handled by DbUpdateConcurrencyExceptionHandler → 409
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Unhandled exception for {Method} {Path}", context.Request.Method, context.Request.Path);
        throw;
    }
});

app.UseMiddleware<GeekRepository.Middleware.LegacyAuthRetiredMiddleware>();
app.UseGeekRepositoryAuth();
app.UseMiddleware<GeekRepository.Infrastructure.Catering.CateringTenantMiddleware>();
app.UseMiddleware<GeekRepository.Infrastructure.Video.VideoTenantMiddleware>();
app.MapControllers()
    .RequireAuthorization(RepositoryAuthConstants.InternalServicePolicy);

var port = Environment.GetEnvironmentVariable("PORT") ?? "5050";
app.Run($"http://0.0.0.0:{port}");

static async Task ApplyPendingMigrationsAsync(WebApplication app, ILogger logger)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    try
    {
        await db.Database.MigrateAsync();
        logger.LogInformation("Platform EF migrations applied successfully.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed applying platform EF migrations. Continuing startup.");
    }
}

static async Task ApplyContentWriterMigrationsAsync(WebApplication app, ILogger logger)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<GeekRepository.Data.ContentWriterDbContext>();
    try
    {
        await db.Database.MigrateAsync();
        logger.LogInformation("ContentWriter (public.web_posts) EF migrations applied successfully.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed applying ContentWriter EF migrations. Continuing startup.");
    }
}

static async Task ApplyContentWriterV3MigrationsAsync(WebApplication app, ILogger logger)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<GeekRepository.Data.ContentWriterV3DbContext>();
    try
    {
        await db.Database.MigrateAsync();
        logger.LogInformation("ContentWriterV3 (content_writer_v3 schema) EF migrations applied successfully.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed applying ContentWriterV3 EF migrations. Continuing startup.");
    }
}

static async Task ApplyContentWriterV4MigrationsAsync(WebApplication app, ILogger logger)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<GeekRepository.Data.ContentWriterV4DbContext>();
    try
    {
        await db.Database.MigrateAsync();
        logger.LogInformation("ContentWriterV4 (content_writer_v4 schema) EF migrations applied successfully.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed applying ContentWriterV4 EF migrations. Continuing startup.");
    }
}

static async Task ApplyContentWriterV2MigrationsAsync(WebApplication app, ILogger logger)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<GeekRepository.Data.ContentWriterV2DbContext>();
    try
    {
        await db.Database.MigrateAsync();
        logger.LogInformation("ContentWriterV2 (content_writer_v2 schema) EF migrations applied successfully.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed applying ContentWriterV2 EF migrations. Continuing startup.");
    }
}

/// <summary>
/// Applies the content_creator migrations, and stops the service if they do not apply.
/// </summary>
/// <remarks>
/// The other Apply* methods here log and continue. That is not a neutral choice: on 2026-09-21 the
/// Geek-Crawler seed-key backfill was throwing 42703 on every boot, the failure was swallowed, and
/// the deployment reported SUCCESS — a schema silently not migrating behind a green deploy.
///
/// content_creator holds the project, client and billing rows, so it does not get that treatment.
/// A failure here means the tables the API is about to serve are not the tables it was built
/// against; serving anyway turns one loud startup error into an unbounded number of confusing
/// runtime ones. It rethrows, which fails the deploy and keeps the previous release running.
///
/// The other contexts are deliberately left alone: Geek-Crawler is failing today, so making them
/// all fatal would crash-loop this service rather than protect anything.
/// </remarks>
static async Task ApplyContentCreatorMigrationsAsync(WebApplication app, ILogger logger)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<GeekRepository.Data.ContentCreatorDbContext>();
    try
    {
        await db.Database.MigrateAsync();
        logger.LogInformation("Content Creator (content_creator schema) EF migrations applied successfully.");
    }
    catch (Exception ex)
    {
        logger.LogCritical(ex, "Failed applying Content Creator EF migrations — refusing to start.");
        throw;
    }
}

static async Task ApplyContentCreatorV2MigrationsAsync(WebApplication app, ILogger logger)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<GeekRepository.Data.ContentCreatorV2DbContext>();
    try
    {
        await db.Database.MigrateAsync();
        logger.LogInformation("Content Creator V2 (content_creator_v2 schema) EF migrations applied successfully.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed applying Content Creator V2 EF migrations. Continuing startup.");
    }
}

static async Task EnsureGeekCrawlerMongoIndexesAsync(WebApplication app, ILogger logger)
{
    try
    {
        var mongo = app.Services.GetRequiredService<GeekRepository.Services.IMongoGeekCrawlerService>();
        await mongo.EnsureIndexesAsync();
        logger.LogInformation("Geek-Crawler Mongo indexes ensured.");
    }
    catch (Exception ex)
    {
        // Indexes are best-effort: Hostinger Mongo can be briefly unreachable (e.g. IPv6
        // from Railway). Do not crash the whole repository — crawler routes will fail
        // loudly until Mongo recovers; everything else must stay up.
        logger.LogError(ex, "Failed ensuring Geek-Crawler Mongo indexes. Continuing startup.");
    }
}

static string NormalizeConnectionString(string rawValue)
{
    var value = rawValue.ReplaceLineEndings("").Trim().Trim('"', '\'');
    if (!value.Contains("://", StringComparison.Ordinal))
        return value;
    try
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var databaseUri))
            return value;
        if (databaseUri.Scheme != "postgres" && databaseUri.Scheme != "postgresql")
            return value;
        var userInfo = databaseUri.UserInfo.Split(':', 2);
        var username = Uri.UnescapeDataString(userInfo[0]);
        var password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty;
        var database = databaseUri.AbsolutePath.Trim('/').Split('/', 2)[0];
        var query = System.Web.HttpUtility.ParseQueryString(databaseUri.Query);
        var sslMode = query["sslmode"] ?? query["ssl_mode"];
        var connBuilder = new NpgsqlConnectionStringBuilder
        {
            Host = databaseUri.Host,
            Port = databaseUri.Port > 0 ? databaseUri.Port : 5432,
            Username = username,
            Password = password,
            Database = database,
        };
        if (!string.IsNullOrWhiteSpace(sslMode) && Enum.TryParse<SslMode>(sslMode, true, out var parsedMode))
            connBuilder.SslMode = parsedMode;
        return connBuilder.ConnectionString;
    }
    catch
    {
        return value;
    }
}

public partial class Program;
