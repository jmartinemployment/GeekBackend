using System.Data;
using System.Text.Json;
using Dapper;
using GeekRepository.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GeekRepository.Infrastructure.Catering;

/// <summary>One due step, as a handler receives it. The worker has already made <see cref="BusinessId"/> the active business.</summary>
public sealed record CateringScheduledJob(Guid Id, Guid BusinessId, string Kind, string Payload, DateTime RunAt, int Attempts);

/// <summary>Runs one kind of scheduled step. Registered in DI; the worker picks the handler whose <see cref="Kind"/> matches.</summary>
public interface ICateringScheduledJobHandler
{
    string Kind { get; }
    Task HandleAsync(CateringScheduledJob job, CancellationToken ct);
}

/// <summary>
/// Schedules a step for the active business (0150_geek_catering_scheduled_jobs.sql), in the request's own transaction, so the step is
/// stored exactly when the change that made it known is. The same (kind, dedupeKey) while still pending moves to the new time.
/// </summary>
public interface ICateringScheduler
{
    Task ScheduleAsync(string kind, object payload, DateTimeOffset runAt, string? dedupeKey, CancellationToken ct);

    /// <summary>Removes the active business's pending (kind, dedupeKey) step, if there is one.</summary>
    Task CancelAsync(string kind, string dedupeKey, CancellationToken ct);
}

public sealed class CateringScheduler(CateringDbContext db, ICateringTenant tenant) : ICateringScheduler
{
    public async Task ScheduleAsync(string kind, object payload, DateTimeOffset runAt, string? dedupeKey, CancellationToken ct)
    {
        if (tenant.BusinessId is not { } business)
            throw new InvalidOperationException("A step cannot be scheduled without an active business.");
        var json = JsonSerializer.Serialize(payload);
        var at = runAt.UtcDateTime;
        if (dedupeKey is null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO geek_catering.scheduled_jobs (id, business_id, kind, payload, run_at)
                VALUES ({Guid.NewGuid()}, {business}, {kind}, CAST({json} AS jsonb), {at})
                """, ct);
            return;
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO geek_catering.scheduled_jobs (id, business_id, kind, payload, run_at, dedupe_key)
            VALUES ({Guid.NewGuid()}, {business}, {kind}, CAST({json} AS jsonb), {at}, {dedupeKey})
            ON CONFLICT (business_id, kind, dedupe_key) WHERE status = 'pending' AND dedupe_key IS NOT NULL
            DO UPDATE SET run_at = EXCLUDED.run_at, payload = EXCLUDED.payload, updated_at = now()
            """, ct);
    }

    public async Task CancelAsync(string kind, string dedupeKey, CancellationToken ct)
    {
        if (tenant.BusinessId is not { } business)
            throw new InvalidOperationException("A step cannot be cancelled without an active business.");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM geek_catering.scheduled_jobs
            WHERE business_id = {business} AND kind = {kind} AND dedupe_key = {dedupeKey} AND status = 'pending'
            """, ct);
    }
}

/// <summary>Retry rules: a failed step tries again after 1, 2, 4 … minutes, at most 6 hours apart, and is dead after <see cref="MaxAttempts"/>.</summary>
public static class CateringSchedulePolicy
{
    public const int MaxAttempts = 8;
    public const string Channel = "geek_catering_scheduled_jobs";

    public static TimeSpan RetryAfter(int attempts) =>
        TimeSpan.FromMinutes(Math.Min(Math.Pow(2, Math.Max(0, attempts - 1)), 360));

    /// <summary>How long to sleep before the earliest pending step: none when it is due, forever (until a notification) when there is none.</summary>
    public static TimeSpan SleepUntil(DateTime? earliest, DateTime now) =>
        earliest is not { } at ? Timeout.InfiniteTimeSpan : at <= now ? TimeSpan.Zero : at - now;
}

/// <summary>
/// The durable scheduler (P1.4). It never reads the table on a timer: it sleeps until the earliest pending run_at, and the table's
/// trigger (pg_notify on <see cref="CateringSchedulePolicy.Channel"/>) wakes it early when an earlier step is stored. Due steps are
/// claimed with FOR UPDATE SKIP LOCKED, so two GeekRepository instances never run the same step. Each runs in its own scope with its
/// business active (role geek_catering_app and app.business_id, transaction-local). At start, steps a stopped process left 'running'
/// go back to 'pending', so a redeploy loses nothing.
/// </summary>
public sealed class CateringSchedulerWorker(
    IDbConnectionFactory connections,
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<CateringSchedulerWorker> logger) : BackgroundService
{
    private const int Batch = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The listening connection dropped or the database is away: reconnect once it can be reached again.
                logger.LogError(ex, "The Geek-Cater scheduler lost its database connection; reconnecting.");
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var listen = (NpgsqlConnection)connections.CreateConnection();
        await listen.OpenAsync(ct);
        await listen.ExecuteAsync($"LISTEN {CateringSchedulePolicy.Channel}");
        await listen.ExecuteAsync("UPDATE geek_catering.scheduled_jobs SET status = 'pending', updated_at = now() WHERE status = 'running'");

        while (!ct.IsCancellationRequested)
        {
            while (await RunDueBatchAsync(ct) == Batch) { }
            var earliest = await listen.ExecuteScalarAsync<DateTime?>(
                "SELECT min(run_at) FROM geek_catering.scheduled_jobs WHERE status = 'pending'");
            var sleep = CateringSchedulePolicy.SleepUntil(earliest, clock.GetUtcNow().UtcDateTime);
            if (sleep == TimeSpan.Zero) continue;
            if (sleep == Timeout.InfiniteTimeSpan) await listen.WaitAsync(ct);
            else await listen.WaitAsync((int)Math.Min(sleep.TotalMilliseconds + 1, int.MaxValue), ct);
        }
    }

    private async Task<int> RunDueBatchAsync(CancellationToken ct)
    {
        List<CateringScheduledJob> due;
        using (var db = connections.CreateConnection())
        {
            due = (await db.QueryAsync<CateringScheduledJob>("""
                UPDATE geek_catering.scheduled_jobs j
                SET status = 'running', attempts = j.attempts + 1, updated_at = now()
                WHERE j.id IN (
                    SELECT id FROM geek_catering.scheduled_jobs
                    WHERE status = 'pending' AND run_at <= now()
                    ORDER BY run_at
                    FOR UPDATE SKIP LOCKED
                    LIMIT @Batch)
                RETURNING j.id AS Id, j.business_id AS BusinessId, j.kind AS Kind, j.payload::text AS Payload, j.run_at AS RunAt, j.attempts AS Attempts
                """, new { Batch })).ToList();
        }

        foreach (var job in due)
        {
            string? failure = null;
            try
            {
                await RunOneAsync(job, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = ex.Message;
                logger.LogError(ex, "Scheduled step {Kind} {JobId} for business {BusinessId} failed (attempt {Attempt}).", job.Kind, job.Id, job.BusinessId, job.Attempts);
            }
            await FinishAsync(job, failure);
        }
        return due.Count;
    }

    private async Task RunOneAsync(CateringScheduledJob job, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetServices<ICateringScheduledJobHandler>().FirstOrDefault(h => h.Kind == job.Kind)
            ?? throw new NoHandlerException(job.Kind);
        scope.ServiceProvider.GetRequiredService<CateringTenant>().BusinessId = job.BusinessId;
        var db = scope.ServiceProvider.GetRequiredService<CateringDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.UseBusinessAsync(job.BusinessId, ct);
        await handler.HandleAsync(job, ct);
        await transaction.CommitAsync(ct);
    }

    private async Task FinishAsync(CateringScheduledJob job, string? failure)
    {
        using var db = connections.CreateConnection();
        if (failure is null)
        {
            await db.ExecuteAsync("UPDATE geek_catering.scheduled_jobs SET status = 'done', last_error = NULL, updated_at = now() WHERE id = @Id", new { job.Id });
            return;
        }
        var dead = job.Attempts >= CateringSchedulePolicy.MaxAttempts || failure.StartsWith(NoHandlerException.Prefix, StringComparison.Ordinal);
        await db.ExecuteAsync("""
            UPDATE geek_catering.scheduled_jobs
            SET status = @Status, last_error = @Failure, run_at = @RunAt, updated_at = now()
            WHERE id = @Id
            """, new
        {
            job.Id,
            Status = dead ? "dead" : "pending",
            Failure = failure.Length > 1000 ? failure[..1000] : failure,
            RunAt = dead ? job.RunAt : clock.GetUtcNow().UtcDateTime + CateringSchedulePolicy.RetryAfter(job.Attempts),
        });
        if (dead) logger.LogCritical("Scheduled step {Kind} {JobId} for business {BusinessId} is dead: {Failure}", job.Kind, job.Id, job.BusinessId, failure);
    }

    private sealed class NoHandlerException(string kind) : Exception($"{Prefix}{kind}")
    {
        public const string Prefix = "No handler for scheduled step kind ";
    }
}
