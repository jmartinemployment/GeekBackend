using Dapper;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.ContentCreator.MultiAgent;

/// <summary>
/// content_creator.daily_post_plans over Dapper (migration 0127): what each workspace's daily posts are written from and when, and how
/// its last day ended. A day is started by a compare-and-set, so two GeekAPI instances never write one plan's day at once, and it ends
/// ready or failed, never running for ever: GeekAPI's start fails a day still running (<see cref="FailInterruptedAsync"/>).
/// </summary>
public sealed class DailyPostPlanRepository(IDbConnectionFactory db, ILogger<DailyPostPlanRepository> logger) : IDailyPostPlanStore
{
    internal const string Columns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        project_id AS ProjectId,
        partner_url AS PartnerUrl,
        enabled AS Enabled,
        hour AS Hour,
        time_zone AS TimeZone,
        mascot_media_id AS MascotMediaId,
        last_day AS LastDay,
        last_state AS LastState,
        last_error AS LastError,
        last_started_at AS LastStartedAt,
        last_finished_at AS LastFinishedAt,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt,
        landing_url AS LandingUrl
        """;

    public async Task<Result<IReadOnlyList<DailyPostPlan>>> ListAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<DailyPostPlan>>("A workspace is required.");
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<PlanRow>(new CommandDefinition($"""
            SELECT {Columns} FROM content_creator.daily_post_plans WHERE workspace_id = @workspaceId ORDER BY created_at, id;
            """, new { workspaceId }, cancellationToken: ct));
        return Result<IReadOnlyList<DailyPostPlan>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<DailyPostPlan>> SaveAsync(Guid workspaceId, SaveDailyPostPlanCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<DailyPostPlan>("A workspace is required.");
        if (DailyPostPlanLimits.Problem(command) is { } problem) return Invalid<DailyPostPlan>(problem);

        await using var conn = await OpenAsync(db, ct);
        try
        {
            var row = await conn.QuerySingleAsync<PlanRow>(new CommandDefinition($"""
                INSERT INTO content_creator.daily_post_plans (workspace_id, project_id, partner_url, enabled, hour, time_zone, mascot_media_id, landing_url)
                VALUES (@workspaceId, @ProjectId, @partnerUrl, @Enabled, @Hour, @timeZone, @MascotMediaId, @LandingUrl)
                ON CONFLICT (workspace_id, project_id, partner_url)
                DO UPDATE SET enabled = EXCLUDED.enabled,
                              hour = EXCLUDED.hour,
                              time_zone = EXCLUDED.time_zone,
                              mascot_media_id = EXCLUDED.mascot_media_id,
                              landing_url = EXCLUDED.landing_url,
                              updated_at = now()
                RETURNING {Columns};
                """,
                new
                {
                    workspaceId,
                    command.ProjectId,
                    partnerUrl = command.PartnerUrl.Trim(),
                    command.Enabled,
                    command.Hour,
                    timeZone = command.TimeZone.Trim(),
                    command.MascotMediaId,
                    command.LandingUrl,
                }, cancellationToken: ct));
            logger.LogInformation("Daily plan {PlanId} of workspace {WorkspaceId} saved: project {ProjectId}, on {Enabled}, at {Hour}:00 {TimeZone}.",
                row.Id, workspaceId, row.ProjectId, row.Enabled, row.Hour, row.TimeZone);
            return Result<DailyPostPlan>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict<DailyPostPlan>("Another daily plan of this workspace is on: one plan writes a day. Turn it off first.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("A daily plan was refused by a check: constraint {Constraint}.", ex.ConstraintName);
            return Invalid<DailyPostPlan>("The daily plan was refused by the database.");
        }
    }

    public async Task<Result<IReadOnlyList<DailyPostPlan>>> ListEnabledAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<PlanRow>(new CommandDefinition($"""
            SELECT {Columns} FROM content_creator.daily_post_plans WHERE enabled ORDER BY created_at, id;
            """, cancellationToken: ct));
        return Result<IReadOnlyList<DailyPostPlan>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<DailyPostPlan>> StartDayAsync(Guid planId, StartDailyPostDayCommand command, CancellationToken ct = default)
    {
        if (planId == Guid.Empty || command is null) return Invalid<DailyPostPlan>("A plan and a day are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<PlanRow>(new CommandDefinition($"""
            UPDATE content_creator.daily_post_plans
               SET last_day = @day::date,
                   last_state = '{DailyPostPlanStates.Running}',
                   last_error = NULL,
                   last_started_at = now(),
                   last_finished_at = NULL,
                   updated_at = now()
             WHERE id = @planId
               AND enabled
               AND last_state IS DISTINCT FROM '{DailyPostPlanStates.Running}'
               AND (@again OR last_day IS NULL OR last_day < @day::date)
            RETURNING {Columns};
            """, new { planId, day = command.Day.ToDateTime(TimeOnly.MinValue), again = command.Again }, cancellationToken: ct));
        if (row is not null) return Result<DailyPostPlan>.Success(row.ToModel());

        var held = await conn.QuerySingleOrDefaultAsync<PlanRow>(new CommandDefinition(
            $"SELECT {Columns} FROM content_creator.daily_post_plans WHERE id = @planId;", new { planId }, cancellationToken: ct));
        if (held is null) return NotFound<DailyPostPlan>("No daily plan has that id.");
        if (!held.Enabled) return Conflict<DailyPostPlan>("This daily plan is off.");
        if (held.LastState == DailyPostPlanStates.Running)
            return Conflict<DailyPostPlan>($"This daily plan is already writing {DayOf(held.LastDay)}.");
        return Conflict<DailyPostPlan>($"This daily plan has already written {DayOf(held.LastDay)}.");
    }

    public async Task<Result<DailyPostPlan>> FinishDayAsync(Guid planId, FinishDailyPostDayCommand command, CancellationToken ct = default)
    {
        if (planId == Guid.Empty || command is null) return Invalid<DailyPostPlan>("A plan and how its day ended are required.");
        if (command.State is not (DailyPostPlanStates.Ready or DailyPostPlanStates.Failed))
            return Invalid<DailyPostPlan>("A day ends ready or failed.");
        if (command.State == DailyPostPlanStates.Failed && Blank(command.Error)) return Invalid<DailyPostPlan>("A failed day says why.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<PlanRow>(new CommandDefinition($"""
            UPDATE content_creator.daily_post_plans
               SET last_state = @State,
                   last_error = @error,
                   last_finished_at = now(),
                   updated_at = now()
             WHERE id = @planId
               AND last_state = '{DailyPostPlanStates.Running}'
               AND last_day = @day::date
            RETURNING {Columns};
            """,
            new
            {
                planId,
                command.State,
                error = command.State == DailyPostPlanStates.Failed ? command.Error!.Trim() : null,
                day = command.Day.ToDateTime(TimeOnly.MinValue),
            }, cancellationToken: ct));
        return row is null
            ? Conflict<DailyPostPlan>($"This daily plan is not writing {command.Day:yyyy-MM-dd}, so how it ended was not recorded.")
            : Result<DailyPostPlan>.Success(row.ToModel());
    }

    public async Task<Result<int>> FailInterruptedAsync(string reason, CancellationToken ct = default)
    {
        if (Blank(reason)) return Invalid<int>("A reason is required.");
        await using var conn = await OpenAsync(db, ct);
        var count = await conn.ExecuteAsync(new CommandDefinition($"""
            UPDATE content_creator.daily_post_plans
               SET last_state = '{DailyPostPlanStates.Failed}',
                   last_error = @reason,
                   last_finished_at = now(),
                   updated_at = now()
             WHERE last_state = '{DailyPostPlanStates.Running}';
            """, new { reason = reason.Trim() }, cancellationToken: ct));
        if (count > 0) logger.LogWarning("{Count} daily plan day(s) still running at GeekAPI's start were failed.", count);
        return Result<int>.Success(count);
    }

    private static string DayOf(DateOnly? day) => day is { } d ? d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : "a day";

    internal sealed class PlanRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid ProjectId { get; init; }
        public string PartnerUrl { get; init; } = "";
        public bool Enabled { get; init; }
        public short Hour { get; init; }
        public string TimeZone { get; init; } = "";
        public Guid? MascotMediaId { get; init; }
        /// <summary>A date column, which Npgsql reads as a DateOnly.</summary>
        public DateOnly? LastDay { get; init; }
        public string? LastState { get; init; }
        public string? LastError { get; init; }
        public DateTime? LastStartedAt { get; init; }
        public DateTime? LastFinishedAt { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }
        /// <summary>The partner's landing page on Jeff's site (migration 0128), or null.</summary>
        public string? LandingUrl { get; init; }

        public DailyPostPlan ToModel() => new(
            Id, WorkspaceId, ProjectId, PartnerUrl, Enabled, Hour, TimeZone, MascotMediaId,
            LastDay, LastState, LastError, Utc(LastStartedAt), Utc(LastFinishedAt),
            Utc(CreatedAt), Utc(UpdatedAt), LandingUrl);
    }
}
