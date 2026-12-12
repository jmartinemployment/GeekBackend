using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;
using Microsoft.Extensions.Options;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// Shared Google Cloud Project YouTube Data API v3 daily limits (reset at midnight Pacific Time).
/// </summary>
public sealed class YouTubeQuotaOptions
{
    public const string SectionName = "YouTubeQuota";

    /// <summary>Project-wide daily upload cap across all workspaces (default 100 uploads/day).</summary>
    public int ProjectMaxUploadsPerDay { get; set; } = 100;

    /// <summary>Project-wide daily YouTube Data API unit cap across all workspaces (default 10,000 units/day).</summary>
    public int ProjectMaxUnitsPerDay { get; set; } = 10_000;

    /// <summary>Per-workspace fair-share daily upload cap so one workspace cannot starve others (default 20 uploads/day).</summary>
    public int WorkspaceMaxUploadsPerDay { get; set; } = 20;

    /// <summary>Per-workspace fair-share daily unit cap (default 3,200 units/day = 2 full uploads on default 10k quota).</summary>
    public int WorkspaceMaxUnitsPerDay { get; set; } = 3_200;

    /// <summary>YouTube Data API v3 <c>videos.insert</c> unit cost (official Google quota cost: 1,600 units).</summary>
    public int UploadUnitCost { get; set; } = 1_600;

    /// <summary>
    /// Optional per-workspace daily API unit cap overrides (e.g. raising a primary workspace to 8,000 units/day
    /// while leaving all other workspaces at <see cref="WorkspaceMaxUnitsPerDay"/>), clamped to <see cref="ProjectMaxUnitsPerDay"/>.
    /// </summary>
    public Dictionary<Guid, int> WorkspaceOverrides { get; set; } = new();

    /// <summary>Effective daily unit cap for <paramref name="workspaceId"/>, clamped to <see cref="ProjectMaxUnitsPerDay"/>.</summary>
    public int WorkspaceMaxUnitsFor(Guid workspaceId)
    {
        var configured = WorkspaceOverrides is not null && WorkspaceOverrides.TryGetValue(workspaceId, out var overrideUnits) && overrideUnits > 0
            ? overrideUnits
            : WorkspaceMaxUnitsPerDay;
        return Math.Max(1, Math.Min(configured, Math.Max(1, ProjectMaxUnitsPerDay)));
    }
}

/// <summary>
/// Reserves shared YouTube daily quota on the Pacific Time day boundary (<c>America/Los_Angeles</c>)
/// before opening a resumable upload session. Fails closed with <see cref="PublishingFailureCodes.PlatformDailyQuotaReached"/>
/// so GeekAPI never burns shared Cloud Project quota mid-upload.
/// </summary>
public sealed class YouTubeQuotaGuard(
    IYouTubeQuotaStore store,
    IOptions<YouTubeQuotaOptions> options,
    TimeProvider? clock = null)
{
    private static readonly TimeZoneInfo PacificZone = ResolvePacificTimeZone();

    /// <summary>Pacific Time calendar day used by YouTube Data API's midnight PT quota reset.</summary>
    public static DateOnly QuotaDayFor(DateTimeOffset utcNow)
    {
        var pacific = TimeZoneInfo.ConvertTime(utcNow.ToUniversalTime(), PacificZone);
        return DateOnly.FromDateTime(pacific.DateTime);
    }

    public async Task<Result<YouTubeQuotaReservation>> ReserveUploadAsync(Guid workspaceId, CancellationToken ct = default)
    {
        var cfg = options.Value;
        var day = QuotaDayFor((clock ?? TimeProvider.System).GetUtcNow());

        var command = new ReserveYouTubeQuotaCommand(
            QuotaDay: day,
            WorkspaceId: workspaceId,
            UploadsRequested: 1,
            UnitsRequested: Math.Max(1, cfg.UploadUnitCost),
            ProjectMaxUploads: Math.Max(1, cfg.ProjectMaxUploadsPerDay),
            ProjectMaxUnits: Math.Max(1, cfg.ProjectMaxUnitsPerDay),
            WorkspaceMaxUploads: Math.Max(1, Math.Min(cfg.WorkspaceMaxUploadsPerDay, cfg.ProjectMaxUploadsPerDay)),
            WorkspaceMaxUnits: cfg.WorkspaceMaxUnitsFor(workspaceId));

        var reserved = await store.ReserveAsync(command, ct).ConfigureAwait(false);
        if (!reserved.IsSuccess)
        {
            return Result<YouTubeQuotaReservation>.Failure(
                $"YouTube daily quota ledger could not be checked, so upload was refused (fail-closed): {reserved.Error}",
                PublishingFailureCodes.PlatformDailyQuotaReached);
        }

        if (!reserved.Value!.Reserved)
        {
            return Result<YouTubeQuotaReservation>.Failure(
                $"{PublishingFailureCodes.PlatformDailyQuotaReached}: {reserved.Value.Reason ?? "Shared YouTube daily quota has been reached."}",
                PublishingFailureCodes.PlatformDailyQuotaReached);
        }

        return reserved;
    }

    /// <summary>
    /// Atomically reserves API read units (default 1 unit for <c>videos.list?part=statistics</c>) against
    /// the shared Pacific Time daily quota ledger without consuming upload slots. Fails closed with
    /// <see cref="PublishingFailureCodes.PlatformDailyQuotaReached"/> when exhausted.
    /// </summary>
    public Task<Result<YouTubeQuotaReservation>> ReserveMetricReadAsync(Guid workspaceId, int units = 1, CancellationToken ct = default) =>
        ReserveUnitsAsync(workspaceId, units, "metric read", ct);

    /// <summary>
    /// Atomically reserves API units (for example 1 unit for <c>videos.list</c>/<c>commentThreads.list</c>
    /// or 50 units for <c>comments.insert</c>) against the shared Pacific Time daily quota ledger without
    /// consuming upload slots. Fails closed with <see cref="PublishingFailureCodes.PlatformDailyQuotaReached"/>.
    /// </summary>
    public async Task<Result<YouTubeQuotaReservation>> ReserveUnitsAsync(
        Guid workspaceId, int units, string operationName = "API call", CancellationToken ct = default)
    {
        var cfg = options.Value;
        var day = QuotaDayFor((clock ?? TimeProvider.System).GetUtcNow());

        var command = new ReserveYouTubeQuotaCommand(
            QuotaDay: day,
            WorkspaceId: workspaceId,
            UploadsRequested: 0,
            UnitsRequested: Math.Max(1, units),
            ProjectMaxUploads: Math.Max(1, cfg.ProjectMaxUploadsPerDay),
            ProjectMaxUnits: Math.Max(1, cfg.ProjectMaxUnitsPerDay),
            WorkspaceMaxUploads: Math.Max(1, Math.Min(cfg.WorkspaceMaxUploadsPerDay, cfg.ProjectMaxUploadsPerDay)),
            WorkspaceMaxUnits: cfg.WorkspaceMaxUnitsFor(workspaceId));

        var reserved = await store.ReserveAsync(command, ct).ConfigureAwait(false);
        if (!reserved.IsSuccess)
        {
            return Result<YouTubeQuotaReservation>.Failure(
                $"YouTube daily quota ledger could not be checked, so {operationName} was refused (fail-closed): {reserved.Error}",
                PublishingFailureCodes.PlatformDailyQuotaReached);
        }

        if (!reserved.Value!.Reserved)
        {
            return Result<YouTubeQuotaReservation>.Failure(
                $"{PublishingFailureCodes.PlatformDailyQuotaReached}: {reserved.Value.Reason ?? "Shared YouTube daily quota has been reached."}",
                PublishingFailureCodes.PlatformDailyQuotaReached);
        }

        return reserved;
    }

    private static TimeZoneInfo ResolvePacificTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
        }
    }
}
