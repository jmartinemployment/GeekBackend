using System.Text.Json;
using Dapper;
using GeekApplication.Models.Video;
using GeekRepository.Auth;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Video;
using GeekRepository.Infrastructure.Video;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace GeekRepository.Controllers.Video;

/// <summary>repo/video/brand and repo/video/public/brand-by-host — white-label tenant brand settings and pre-login host lookup.</summary>
[ApiController]
[Route("repo/video")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class VideoBrandRepoController(VideoDbContext db, VideoTenant tenant) : ControllerBase
{
    [HttpGet("brand")]
    public async Task<IActionResult> GetBrand(CancellationToken ct)
    {
        if (tenant.WorkspaceId is not { } workspaceId || workspaceId == Guid.Empty)
            return VideoRepoSupport.Invalid($"{VideoTenantMiddleware.Header} is required.");

        var row = await db.TenantBrands.AsNoTracking()
            .FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId, ct);

        return row is null
            ? VideoRepoSupport.NotFound("No tenant brand is configured for this workspace.")
            : Ok(VideoRepoSupport.ToBrandDto(row));
    }

    [HttpPut("brand")]
    public async Task<IActionResult> UpsertBrand([FromBody] UpsertTenantBrandCommand? command, CancellationToken ct)
    {
        if (tenant.WorkspaceId is not { } workspaceId || workspaceId == Guid.Empty)
            return VideoRepoSupport.Invalid($"{VideoTenantMiddleware.Header} is required.");
        if (command is null)
            return VideoRepoSupport.Invalid("A brand payload is required.");

        var slug = command.Slug?.Trim().ToLowerInvariant() ?? "";
        if (!VideoBrandRules.IsValidSlug(slug))
            return VideoRepoSupport.Invalid("Slug must be 2 to 42 lowercase letters, digits, or inner hyphens.");

        var appName = command.AppName?.Trim() ?? "";
        if (appName.Length is 0 or > 120 || appName.Any(char.IsControl))
            return VideoRepoSupport.Invalid("App name must be 1 to 120 characters without control characters.");

        string? customDomain = null;
        if (!string.IsNullOrWhiteSpace(command.CustomDomain))
        {
            customDomain = VideoBrandRules.CanonicalHost(command.CustomDomain);
            if (customDomain is null)
                return VideoRepoSupport.Invalid("Custom domain is not a valid hostname.");
        }

        var defaultFps = command.DefaultFps ?? VideoBrandRules.DefaultFps;
        if (defaultFps is <= 0 or > 120)
            return VideoRepoSupport.Invalid("Default fps must be between 1 and 120.");

        var defaultVoiceId = string.IsNullOrWhiteSpace(command.DefaultVoiceId)
            ? VideoBrandRules.DefaultVoiceId
            : command.DefaultVoiceId.Trim();
        var defaultResolution = string.IsNullOrWhiteSpace(command.DefaultResolution)
            ? VideoBrandRules.DefaultResolution
            : command.DefaultResolution.Trim();

        var themeTokensJson = VideoRepoSupport.SerializeJson(command.ThemeTokens ?? new ThemeTokensDto());
        var brandAssetsJson = VideoRepoSupport.SerializeJson(
            command.BrandAssets ?? new Dictionary<string, string>(StringComparer.Ordinal));
        var now = DateTime.UtcNow;

        var row = await db.TenantBrands.FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId, ct);
        if (row is null)
        {
            row = new TenantBrandRow
            {
                WorkspaceId = workspaceId,
                Slug = slug,
                CustomDomain = customDomain,
                AppName = appName,
                LogoMediaId = command.LogoMediaId,
                FaviconMediaId = command.FaviconMediaId,
                WatermarkMediaId = command.WatermarkMediaId,
                ThemeTokensJson = themeTokensJson,
                DefaultVoiceId = defaultVoiceId,
                DefaultFps = defaultFps,
                DefaultResolution = defaultResolution,
                BrandAssetsJson = brandAssetsJson,
                UpdatedAt = now,
            };
            db.TenantBrands.Add(row);
        }
        else
        {
            row.Slug = slug;
            row.CustomDomain = customDomain;
            row.AppName = appName;
            row.LogoMediaId = command.LogoMediaId;
            row.FaviconMediaId = command.FaviconMediaId;
            row.WatermarkMediaId = command.WatermarkMediaId;
            row.ThemeTokensJson = themeTokensJson;
            row.DefaultVoiceId = defaultVoiceId;
            row.DefaultFps = defaultFps;
            row.DefaultResolution = defaultResolution;
            row.BrandAssetsJson = brandAssetsJson;
            row.UpdatedAt = now;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return VideoRepoSupport.Conflict("That slug or custom domain is already in use.");
        }

        return Ok(VideoRepoSupport.ToBrandDto(row));
    }

    [HttpGet("public/brand-by-host")]
    public async Task<IActionResult> ResolveByHost([FromQuery] string? host, CancellationToken ct)
    {
        var canonicalHost = VideoBrandRules.CanonicalHost(host);
        if (canonicalHost is null)
            return VideoRepoSupport.Invalid("A valid host query parameter is required.");

        if (!db.Database.IsRelational())
        {
            var fallback = await db.TenantBrands.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(
                    x => x.CustomDomain == canonicalHost || x.Slug + "." + VideoBrandRules.PlatformHostSuffix == canonicalHost,
                    ct);
            return fallback is null
                ? VideoRepoSupport.NotFound("No tenant brand matches that host.")
                : Ok(new PublicTenantThemeDto(
                    fallback.WorkspaceId,
                    fallback.Slug,
                    fallback.AppName,
                    fallback.LogoMediaId,
                    fallback.FaviconMediaId,
                    VideoRepoSupport.DeserializeOrDefault(fallback.ThemeTokensJson, new ThemeTokensDto())));
        }

        var conn = db.Database.GetDbConnection();
        var tx = db.Database.CurrentTransaction?.GetDbTransaction();
        var found = await conn.QueryFirstOrDefaultAsync<PublicBrandSqlRow>(new CommandDefinition(
            """
            SELECT workspace_id AS WorkspaceId,
                   slug AS Slug,
                   app_name AS AppName,
                   logo_media_id AS LogoMediaId,
                   favicon_media_id AS FaviconMediaId,
                   theme_tokens_json::text AS ThemeTokensJson
              FROM geek_video.resolve_tenant_brand_by_host(@host)
            """,
            new { host = canonicalHost },
            transaction: tx,
            cancellationToken: ct));

        if (found is null)
            return VideoRepoSupport.NotFound("No tenant brand matches that host.");

        return Ok(new PublicTenantThemeDto(
            found.WorkspaceId,
            found.Slug,
            found.AppName,
            found.LogoMediaId,
            found.FaviconMediaId,
            VideoRepoSupport.DeserializeOrDefault(found.ThemeTokensJson, new ThemeTokensDto())));
    }

    private sealed class PublicBrandSqlRow
    {
        public Guid WorkspaceId { get; init; }
        public string Slug { get; init; } = "";
        public string AppName { get; init; } = "";
        public Guid? LogoMediaId { get; init; }
        public Guid? FaviconMediaId { get; init; }
        public string ThemeTokensJson { get; init; } = "{}";
    }
}

public sealed record VideoRefusal(string Code, string Message);

internal static class VideoRepoSupport
{
    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static BadRequestObjectResult Invalid(string message) =>
        new(new VideoRefusal(VideoFailureCodes.InvalidRequest, message));

    public static NotFoundObjectResult NotFound(string message) =>
        new(new VideoRefusal(VideoFailureCodes.NotFound, message));

    public static ConflictObjectResult Conflict(string message, string code = VideoFailureCodes.Conflict) =>
        new(new VideoRefusal(code, message));

    public static ObjectResult TooManyRequests(string message) =>
        new(new VideoRefusal(VideoFailureCodes.RateLimited, message))
        {
            StatusCode = StatusCodes.Status429TooManyRequests,
        };

    public static string SerializeJson<T>(T value) => JsonSerializer.Serialize(value, JsonOpts);

    public static T DeserializeOrDefault<T>(string? json, T fallback)
    {
        if (string.IsNullOrWhiteSpace(json)) return fallback;
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOpts) ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    public static DateTimeOffset ToUtcOffset(DateTime dt) =>
        new(DateTime.SpecifyKind(dt, DateTimeKind.Utc), TimeSpan.Zero);

    public static DateTimeOffset? ToUtcOffset(DateTime? dt) =>
        dt is { } value ? ToUtcOffset(value) : null;

    public static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static TenantBrandDto ToBrandDto(TenantBrandRow row) => new(
        row.WorkspaceId,
        row.Slug,
        row.CustomDomain,
        row.AppName,
        row.LogoMediaId,
        row.FaviconMediaId,
        row.WatermarkMediaId,
        DeserializeOrDefault(row.ThemeTokensJson, new ThemeTokensDto()),
        row.DefaultVoiceId,
        row.DefaultFps,
        row.DefaultResolution,
        DeserializeOrDefault<Dictionary<string, string>>(row.BrandAssetsJson, new Dictionary<string, string>(StringComparer.Ordinal)),
        ToUtcOffset(row.UpdatedAt));

    public static VideoProjectDto ToProjectDto(VideoProjectRow row) => new(
        row.Id,
        row.WorkspaceId,
        row.SourceType,
        row.RagProjectId,
        row.SourcePageId,
        row.SourceUrl,
        row.SourceTitle,
        row.ContentAngle,
        row.Status,
        row.Version,
        row.LongFormMediaId,
        row.ThumbnailMediaId,
        row.DurationMs,
        row.LocalProjectPath,
        row.YoutubeDraftId,
        row.YoutubePostId,
        row.YoutubeUrl,
        row.CreatedByUserId,
        ToUtcOffset(row.CreatedAt),
        ToUtcOffset(row.UpdatedAt));

    public static VideoStoryboardDto ToStoryboardDto(VideoStoryboardRow row) => new(
        row.Id,
        row.WorkspaceId,
        row.VideoProjectId,
        row.Title,
        row.Description,
        DeserializeOrDefault<List<string>>(row.TagsJson, []),
        row.VoiceId,
        row.CanvasColor,
        row.AspectRatio,
        row.Fps,
        DeserializeOrDefault<List<VideoSceneDto>>(row.ScenesJson, []),
        DeserializeOrDefault(row.GuardrailReportJson, GuardrailReportDto.Empty),
        row.Version,
        ToUtcOffset(row.UpdatedAt));

    public static VideoShortDto ToShortDto(VideoShortRow row) => new(
        row.Id,
        row.WorkspaceId,
        row.VideoProjectId,
        row.Title,
        row.HookText,
        row.SourceMode,
        DeserializeOrDefault<List<string>>(row.SceneIdsJson, []),
        row.StartMs,
        row.EndMs,
        row.CropMode,
        row.CaptionStyle,
        row.CtaText,
        row.LocalProjectPath,
        row.OutputMediaId,
        row.ThumbnailMediaId,
        row.Status,
        ToUtcOffset(row.CreatedAt),
        ToUtcOffset(row.UpdatedAt));

    public static RenderJobDto ToRenderJobDto(RenderJobRow row) => new(
        row.Id,
        row.WorkspaceId,
        row.VideoProjectId,
        row.VideoShortId,
        row.JobType,
        DeserializeOrDefault(
            row.RenderSpecJson,
            new RenderSpecDto(row.Id, row.WorkspaceId, row.VideoProjectId, row.VideoShortId, row.JobType)),
        row.Status,
        row.ProgressPct,
        row.WorkerId,
        ToUtcOffset(row.LeaseExpiresAt),
        row.LocalProjectPath,
        row.OutputMediaId,
        row.ThumbnailMediaId,
        row.ErrorMessage,
        ToUtcOffset(row.CreatedAt),
        ToUtcOffset(row.UpdatedAt),
        ToUtcOffset(row.CompletedAt));

    public static TenantRenderQuotaDto ToQuotaDto(TenantRenderQuotaRow row) => new(
        row.WorkspaceId,
        row.MaxConcurrentJobs,
        row.DailyRenderLimit,
        row.MonthlyRenderLimit,
        ToUtcOffset(row.UpdatedAt));

    public static VideoBillingOutboxEventDto ToBillingOutboxDto(BillingOutboxEventRow row) => new(
        row.Id,
        row.WorkspaceId,
        row.RenderJobId,
        row.EventType,
        row.Subject,
        row.PayloadJson,
        row.Status,
        row.Attempts,
        ToUtcOffset(row.NextAttemptAt),
        ToUtcOffset(row.DeliveredAt),
        row.LastError,
        ToUtcOffset(row.CreatedAt),
        ToUtcOffset(row.UpdatedAt));
}
