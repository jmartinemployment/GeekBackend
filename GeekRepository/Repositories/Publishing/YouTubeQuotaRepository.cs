using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// Shared daily YouTube API quota ledger (<c>geek_publishing.youtube_quota_ledger</c>), keyed by Pacific Time
/// <c>quota_day</c> and <c>workspace_id</c>. Uses a per-day advisory transaction lock so concurrent uploads
/// across workspaces atomically enforce project-wide and per-workspace fair-share caps.
/// </summary>
public sealed class YouTubeQuotaRepository(IDbConnectionFactory db) : IYouTubeQuotaStore
{
    public async Task<Result<YouTubeQuotaReservation>> ReserveAsync(ReserveYouTubeQuotaCommand command, CancellationToken ct = default)
    {
        if (command is null) return Invalid<YouTubeQuotaReservation>("A quota reservation request is required.");
        if (command.WorkspaceId == Guid.Empty) return Invalid<YouTubeQuotaReservation>("A workspace is required.");
        if (command.UploadsRequested < 0 || command.UnitsRequested < 0)
            return Invalid<YouTubeQuotaReservation>("Requested uploads and units cannot be negative.");
        if (command.UploadsRequested == 0 && command.UnitsRequested == 0)
            return Invalid<YouTubeQuotaReservation>("At least one upload or unit must be requested.");
        if (command.ProjectMaxUploads <= 0 || command.ProjectMaxUnits <= 0 || command.WorkspaceMaxUploads <= 0 || command.WorkspaceMaxUnits <= 0)
            return Invalid<YouTubeQuotaReservation>("Daily quota limits must be positive.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Advisory lock scoped to the Pacific Time quota_day so concurrent uploads cannot race past shared caps.
        var dayLockKey = ((long)command.QuotaDay.DayNumber << 16) ^ 0x5954L;
        await conn.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(@dayLockKey);",
            new { dayLockKey },
            tx,
            cancellationToken: ct));

        var dayDate = command.QuotaDay.ToDateTime(TimeOnly.MinValue);

        var projectTotals = await conn.QuerySingleAsync<TotalsRow>(new CommandDefinition("""
            SELECT COALESCE(SUM(uploads_used), 0)::int AS UploadsUsed,
                   COALESCE(SUM(units_used), 0)::int AS UnitsUsed
              FROM geek_publishing.youtube_quota_ledger
             WHERE quota_day = @dayDate::date;
            """, new { dayDate }, tx, cancellationToken: ct));

        var workspaceTotals = await conn.QuerySingleOrDefaultAsync<TotalsRow>(new CommandDefinition("""
            SELECT uploads_used AS UploadsUsed,
                   units_used AS UnitsUsed
              FROM geek_publishing.youtube_quota_ledger
             WHERE quota_day = @dayDate::date
               AND workspace_id = @WorkspaceId;
            """, new { dayDate, command.WorkspaceId }, tx, cancellationToken: ct)) ?? new TotalsRow();

        if (projectTotals.UploadsUsed + command.UploadsRequested > command.ProjectMaxUploads)
        {
            await tx.RollbackAsync(ct);
            return Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(
                false, command.QuotaDay, projectTotals.UploadsUsed, projectTotals.UnitsUsed,
                workspaceTotals.UploadsUsed, workspaceTotals.UnitsUsed,
                $"Shared YouTube daily upload cap reached ({projectTotals.UploadsUsed}/{command.ProjectMaxUploads} uploads used on {command.QuotaDay:yyyy-MM-dd} PT)."));
        }

        if (projectTotals.UnitsUsed + command.UnitsRequested > command.ProjectMaxUnits)
        {
            await tx.RollbackAsync(ct);
            return Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(
                false, command.QuotaDay, projectTotals.UploadsUsed, projectTotals.UnitsUsed,
                workspaceTotals.UploadsUsed, workspaceTotals.UnitsUsed,
                $"Shared YouTube daily API unit cap reached ({projectTotals.UnitsUsed}/{command.ProjectMaxUnits} units used on {command.QuotaDay:yyyy-MM-dd} PT)."));
        }

        if (workspaceTotals.UploadsUsed + command.UploadsRequested > command.WorkspaceMaxUploads)
        {
            await tx.RollbackAsync(ct);
            return Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(
                false, command.QuotaDay, projectTotals.UploadsUsed, projectTotals.UnitsUsed,
                workspaceTotals.UploadsUsed, workspaceTotals.UnitsUsed,
                $"Workspace YouTube daily upload fair-share cap reached ({workspaceTotals.UploadsUsed}/{command.WorkspaceMaxUploads} uploads used on {command.QuotaDay:yyyy-MM-dd} PT)."));
        }

        if (workspaceTotals.UnitsUsed + command.UnitsRequested > command.WorkspaceMaxUnits)
        {
            await tx.RollbackAsync(ct);
            return Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(
                false, command.QuotaDay, projectTotals.UploadsUsed, projectTotals.UnitsUsed,
                workspaceTotals.UploadsUsed, workspaceTotals.UnitsUsed,
                $"Workspace YouTube daily API unit fair-share cap reached ({workspaceTotals.UnitsUsed}/{command.WorkspaceMaxUnits} units used on {command.QuotaDay:yyyy-MM-dd} PT)."));
        }

        var updatedWorkspace = await conn.QuerySingleAsync<TotalsRow>(new CommandDefinition("""
            INSERT INTO geek_publishing.youtube_quota_ledger (quota_day, workspace_id, uploads_used, units_used, updated_at)
            VALUES (@dayDate::date, @WorkspaceId, @UploadsRequested, @UnitsRequested, now())
            ON CONFLICT (quota_day, workspace_id) DO UPDATE
               SET uploads_used = geek_publishing.youtube_quota_ledger.uploads_used + EXCLUDED.uploads_used,
                   units_used   = geek_publishing.youtube_quota_ledger.units_used + EXCLUDED.units_used,
                   updated_at   = now()
            RETURNING uploads_used AS UploadsUsed, units_used AS UnitsUsed;
            """, new { dayDate, command.WorkspaceId, command.UploadsRequested, command.UnitsRequested }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);

        return Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(
            true,
            command.QuotaDay,
            projectTotals.UploadsUsed + command.UploadsRequested,
            projectTotals.UnitsUsed + command.UnitsRequested,
            updatedWorkspace.UploadsUsed,
            updatedWorkspace.UnitsUsed));
    }

    public async Task<Result<YouTubeQuotaUsage>> GetUsageAsync(DateOnly quotaDay, Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<YouTubeQuotaUsage>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var dayDate = quotaDay.ToDateTime(TimeOnly.MinValue);

        var projectTotals = await conn.QuerySingleAsync<TotalsRow>(new CommandDefinition("""
            SELECT COALESCE(SUM(uploads_used), 0)::int AS UploadsUsed,
                   COALESCE(SUM(units_used), 0)::int AS UnitsUsed
              FROM geek_publishing.youtube_quota_ledger
             WHERE quota_day = @dayDate::date;
            """, new { dayDate }, cancellationToken: ct));

        var workspaceTotals = await conn.QuerySingleOrDefaultAsync<TotalsRow>(new CommandDefinition("""
            SELECT uploads_used AS UploadsUsed,
                   units_used AS UnitsUsed
              FROM geek_publishing.youtube_quota_ledger
             WHERE quota_day = @dayDate::date
               AND workspace_id = @workspaceId;
            """, new { dayDate, workspaceId }, cancellationToken: ct)) ?? new TotalsRow();

        return Result<YouTubeQuotaUsage>.Success(new YouTubeQuotaUsage(
            quotaDay,
            projectTotals.UploadsUsed,
            projectTotals.UnitsUsed,
            workspaceTotals.UploadsUsed,
            workspaceTotals.UnitsUsed));
    }

    private sealed class TotalsRow
    {
        public int UploadsUsed { get; init; }
        public int UnitsUsed { get; init; }
    }
}
