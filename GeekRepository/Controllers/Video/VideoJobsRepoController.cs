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

/// <summary>
/// repo/video/jobs and repo/video/worker/* — workspace-scoped job queue/cancel endpoints
/// plus cross-workspace worker claim, heartbeat, complete, and fail operations via SECURITY DEFINER functions.
/// </summary>
[ApiController]
[Route("repo/video")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class VideoJobsRepoController(VideoDbContext db, VideoTenant tenant) : ControllerBase
{
    private static readonly string[] NonTerminalJobStatuses =
    [
        RenderJobStatuses.Queued,
        RenderJobStatuses.Claimed,
        RenderJobStatuses.GeneratingSpeech,
        RenderJobStatuses.Assembling,
        RenderJobStatuses.Exporting,
        RenderJobStatuses.Uploading,
    ];

    [HttpGet("quota")]
    public async Task<IActionResult> GetQuota(CancellationToken ct)
    {
        if (tenant.WorkspaceId is not { } workspaceId || workspaceId == Guid.Empty)
            return VideoRepoSupport.Invalid($"{VideoTenantMiddleware.Header} is required.");

        var usage = await ComputeRenderUsageAsync(workspaceId, DateTime.UtcNow, ct);
        return Ok(usage);
    }

    [HttpPut("quota")]
    public async Task<IActionResult> UpsertQuota([FromBody] UpsertTenantRenderQuotaCommand? command, CancellationToken ct)
    {
        if (tenant.WorkspaceId is not { } workspaceId || workspaceId == Guid.Empty)
            return VideoRepoSupport.Invalid($"{VideoTenantMiddleware.Header} is required.");
        if (VideoQuotaRules.Validate(command) is { } validationError)
            return VideoRepoSupport.Invalid(validationError);

        var now = DateTime.UtcNow;
        var row = await db.TenantRenderQuotas.FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId, ct);
        if (row is null)
        {
            row = new TenantRenderQuotaRow
            {
                WorkspaceId = workspaceId,
                MaxConcurrentJobs = command!.MaxConcurrentJobs,
                DailyRenderLimit = command.DailyRenderLimit,
                MonthlyRenderLimit = command.MonthlyRenderLimit,
                UpdatedAt = now,
            };
            db.TenantRenderQuotas.Add(row);
        }
        else
        {
            row.MaxConcurrentJobs = command!.MaxConcurrentJobs;
            row.DailyRenderLimit = command.DailyRenderLimit;
            row.MonthlyRenderLimit = command.MonthlyRenderLimit;
            row.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return Ok(VideoRepoSupport.ToQuotaDto(row));
    }

    [HttpPost("jobs")]
    public async Task<IActionResult> EnqueueJob([FromBody] EnqueueRenderJobCommand? command, CancellationToken ct)
    {
        if (tenant.WorkspaceId is not { } workspaceId || workspaceId == Guid.Empty)
            return VideoRepoSupport.Invalid($"{VideoTenantMiddleware.Header} is required.");
        if (command is null)
            return VideoRepoSupport.Invalid("A render job payload is required.");
        if (command.RenderSpec is null)
            return VideoRepoSupport.Invalid("renderSpec is required.");
        if (command.VideoProjectId == Guid.Empty)
            return VideoRepoSupport.Invalid("videoProjectId is required.");
        if (!RenderJobTypes.IsKnown(command.JobType))
            return VideoRepoSupport.Invalid("Invalid jobType.");
        if (command.JobType == RenderJobTypes.ShortRepurpose && command.VideoShortId is null)
            return VideoRepoSupport.Invalid("videoShortId is required for short_repurpose jobs.");

        var project = await db.VideoProjects.FirstOrDefaultAsync(x => x.Id == command.VideoProjectId, ct);
        if (project is null)
            return VideoRepoSupport.NotFound("Video project not found.");

        VideoShortRow? shortRow = null;
        if (command.VideoShortId is { } shortId)
        {
            shortRow = await db.VideoShorts
                .FirstOrDefaultAsync(x => x.Id == shortId && x.VideoProjectId == project.Id, ct);
            if (shortRow is null)
                return VideoRepoSupport.NotFound("Video Short not found for that project.");
        }

        var now = DateTime.UtcNow;
        if (db.Database.IsRelational())
        {
            var lockKey = $"geek_video.quota:{workspaceId:N}";
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))",
                ct);
        }

        var usage = await ComputeRenderUsageAsync(workspaceId, now, ct);
        if (VideoQuotaRules.CheckQuotaExceeded(usage) is { } quotaError)
            return VideoRepoSupport.TooManyRequests(quotaError);

        var jobId = command.JobId is { } providedId && providedId != Guid.Empty ? providedId : Guid.NewGuid();
        var spec = command.RenderSpec with
        {
            JobId = jobId,
            WorkspaceId = workspaceId,
            VideoProjectId = project.Id,
            VideoShortId = command.VideoShortId,
            JobType = command.JobType,
            ScenePadMs = command.RenderSpec.ScenePadMs > 0
                ? command.RenderSpec.ScenePadMs
                : VideoBrandRules.DefaultScenePadMs,
        };

        var row = new RenderJobRow
        {
            Id = jobId,
            VideoProjectId = project.Id,
            VideoShortId = command.VideoShortId,
            JobType = command.JobType,
            RenderSpecJson = VideoRepoSupport.SerializeJson(spec),
            Status = RenderJobStatuses.Queued,
            ProgressPct = 0,
            LocalProjectPath = VideoRepoSupport.TrimOrNull(command.LocalProjectPath ?? spec.LocalProjectPath),
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.RenderJobs.Add(row);

        if (shortRow is not null)
        {
            shortRow.Status = VideoShortStatuses.Queued;
            shortRow.UpdatedAt = now;
        }
        else if (command.JobType is RenderJobTypes.LongForm or RenderJobTypes.ReExport)
        {
            project.Status = VideoProjectStatuses.Queued;
            project.UpdatedAt = now;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return VideoRepoSupport.Conflict("Video project or Short was modified concurrently. Re-read and retry.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return VideoRepoSupport.Conflict($"Render job {jobId} already exists.");
        }

        return Created($"/repo/video/jobs/{row.Id}", VideoRepoSupport.ToRenderJobDto(row));
    }

    [HttpGet("jobs")]
    public async Task<IActionResult> ListJobs([FromQuery] Guid? projectId, CancellationToken ct)
    {
        if (tenant.WorkspaceId is not { } workspaceId || workspaceId == Guid.Empty)
            return VideoRepoSupport.Invalid($"{VideoTenantMiddleware.Header} is required.");

        var query = db.RenderJobs.AsNoTracking();
        if (projectId is { } pid && pid != Guid.Empty)
        {
            query = query.Where(x => x.VideoProjectId == pid);
        }

        var rows = await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .ToListAsync(ct);

        return Ok(rows.Select(VideoRepoSupport.ToRenderJobDto).ToList());
    }

    [HttpGet("jobs/{jobId:guid}")]
    public async Task<IActionResult> GetJob(Guid jobId, CancellationToken ct)
    {
        if (tenant.WorkspaceId is not { } workspaceId || workspaceId == Guid.Empty)
            return VideoRepoSupport.Invalid($"{VideoTenantMiddleware.Header} is required.");

        var row = await db.RenderJobs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct);
        return row is null
            ? VideoRepoSupport.NotFound("Render job not found.")
            : Ok(VideoRepoSupport.ToRenderJobDto(row));
    }

    [HttpPost("jobs/{jobId:guid}/cancel")]
    public async Task<IActionResult> CancelJob(Guid jobId, CancellationToken ct)
    {
        if (tenant.WorkspaceId is not { } workspaceId || workspaceId == Guid.Empty)
            return VideoRepoSupport.Invalid($"{VideoTenantMiddleware.Header} is required.");

        if (db.Database.IsRelational())
        {
            var cancelled = (await db.RenderJobs
                .FromSqlInterpolated($"SELECT * FROM geek_video.cancel_render_job({jobId})")
                .AsNoTracking()
                .ToListAsync(ct))
                .FirstOrDefault();
            if (cancelled is not null)
                return Ok(VideoRepoSupport.ToRenderJobDto(cancelled));

            var current = await db.RenderJobs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct);
            return current is null
                ? VideoRepoSupport.NotFound("Render job not found.")
                : VideoRepoSupport.Conflict($"Render job is already {current.Status}.");
        }

        var row = await db.RenderJobs.FirstOrDefaultAsync(x => x.Id == jobId, ct);
        if (row is null)
            return VideoRepoSupport.NotFound("Render job not found.");

        if (RenderJobStatuses.IsTerminal(row.Status))
            return VideoRepoSupport.Conflict($"Render job is already {row.Status}.");

        var originalStatus = row.Status;
        var now = DateTime.UtcNow;
        db.Entry(row).Property(x => x.Status).OriginalValue = originalStatus;
        row.Status = RenderJobStatuses.Cancelled;
        row.LeaseExpiresAt = null;
        row.CompletedAt = now;
        row.UpdatedAt = now;

        if (row.VideoShortId is { } shortId)
        {
            var shortRow = await db.VideoShorts.FirstOrDefaultAsync(x => x.Id == shortId, ct);
            if (shortRow is not null && shortRow.Status is VideoShortStatuses.Queued or VideoShortStatuses.Rendering)
            {
                shortRow.Status = shortRow.OutputMediaId is not null
                    ? VideoShortStatuses.Rendered
                    : VideoShortStatuses.Planned;
                shortRow.UpdatedAt = now;
            }
        }
        else if (row.JobType is RenderJobTypes.LongForm or RenderJobTypes.ReExport)
        {
            var project = await db.VideoProjects.FirstOrDefaultAsync(x => x.Id == row.VideoProjectId, ct);
            if (project is not null && project.Status is VideoProjectStatuses.Queued or VideoProjectStatuses.Rendering)
            {
                if (project.LongFormMediaId is not null)
                {
                    project.Status = VideoProjectStatuses.Rendered;
                }
                else
                {
                    var hasStoryboard = await db.VideoStoryboards.AsNoTracking()
                        .AnyAsync(x => x.VideoProjectId == project.Id, ct);
                    project.Status = hasStoryboard
                        ? VideoProjectStatuses.StoryboardReady
                        : VideoProjectStatuses.Draft;
                }
                project.UpdatedAt = now;
            }
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var latest = await db.RenderJobs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct);
            return latest is null
                ? VideoRepoSupport.NotFound("Render job not found.")
                : VideoRepoSupport.Conflict($"Render job is already {latest.Status}.");
        }

        return Ok(VideoRepoSupport.ToRenderJobDto(row));
    }

    // ----- Cross-workspace worker endpoints (SECURITY DEFINER SQL functions) -----

    [HttpPost("worker/claim-next")]
    public async Task<IActionResult> ClaimNext([FromBody] ClaimNextRenderJobCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.WorkerId))
            return VideoRepoSupport.Invalid("workerId is required.");

        var workerId = command.WorkerId.Trim();
        var leaseSeconds = Math.Clamp(command.LeaseSeconds, 15, 3600);

        if (!db.Database.IsRelational())
            return Ok(new ClaimNextRenderJobResponse(null));

        var rows = await db.RenderJobs
            .FromSqlInterpolated($"SELECT * FROM geek_video.claim_next_render_job({workerId}, {leaseSeconds})")
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(ct);

        var row = rows.FirstOrDefault();
        return Ok(new ClaimNextRenderJobResponse(row is null ? null : VideoRepoSupport.ToRenderJobDto(row)));
    }

    [HttpGet("worker/jobs/{jobId:guid}")]
    public async Task<IActionResult> GetWorkerJob(Guid jobId, CancellationToken ct)
    {
        var row = await FetchWorkerJobAsync(jobId, ct);
        return row is null
            ? VideoRepoSupport.NotFound("Render job not found.")
            : Ok(VideoRepoSupport.ToRenderJobDto(row));
    }

    [HttpPost("worker/jobs/{jobId:guid}/claim")]
    public async Task<IActionResult> ClaimJob(Guid jobId, [FromBody] ClaimRenderJobCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.WorkerId))
            return VideoRepoSupport.Invalid("workerId is required.");

        var workerId = command.WorkerId.Trim();
        var leaseSeconds = Math.Clamp(command.LeaseSeconds, 15, 3600);

        if (!db.Database.IsRelational())
            return VideoRepoSupport.NotFound("Render job not found.");

        var rows = await db.RenderJobs
            .FromSqlInterpolated($"SELECT * FROM geek_video.claim_render_job({jobId}, {workerId}, {leaseSeconds})")
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(ct);

        var row = rows.FirstOrDefault();
        if (row is not null)
            return Ok(VideoRepoSupport.ToRenderJobDto(row));

        var existing = await FetchWorkerJobAsync(jobId, ct);
        return existing is null
            ? VideoRepoSupport.NotFound("Render job not found.")
            : VideoRepoSupport.Conflict($"Render job {jobId} cannot be claimed in status '{existing.Status}'.");
    }

    [HttpPost("worker/jobs/{jobId:guid}/heartbeat")]
    public async Task<IActionResult> Heartbeat(Guid jobId, [FromBody] ExtendRenderJobLeaseCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.WorkerId))
            return VideoRepoSupport.Invalid("workerId is required.");
        if (command.Status is not null && !RenderJobStatuses.IsActive(command.Status))
            return VideoRepoSupport.Invalid("Heartbeat status must be an active render status.");
        if (command.ProgressPct is < 0 or > 100)
            return VideoRepoSupport.Invalid("progressPct must be between 0 and 100.");

        var workerId = command.WorkerId.Trim();
        var extendSeconds = Math.Clamp(command.ExtendSeconds, 15, 3600);

        if (!db.Database.IsRelational())
            return VideoRepoSupport.NotFound("Render job not found.");

        var rows = await db.RenderJobs
            .FromSqlInterpolated(
                $"SELECT * FROM geek_video.extend_render_job_lease({jobId}, {workerId}, {extendSeconds}, {command.Status}, {command.ProgressPct})")
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(ct);

        var row = rows.FirstOrDefault();
        if (row is not null)
            return Ok(VideoRepoSupport.ToRenderJobDto(row));

        var existing = await FetchWorkerJobAsync(jobId, ct);
        return existing is null
            ? VideoRepoSupport.NotFound("Render job not found.")
            : VideoRepoSupport.Conflict(
                $"Worker '{workerId}' no longer holds an active lease for job {jobId}.",
                VideoFailureCodes.LockLost);
    }

    [HttpPost("worker/jobs/{jobId:guid}/complete")]
    public async Task<IActionResult> Complete(Guid jobId, [FromBody] CompleteRenderJobCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.WorkerId))
            return VideoRepoSupport.Invalid("workerId is required.");
        if (command.DurationMs is < 0)
            return VideoRepoSupport.Invalid("durationMs cannot be negative.");
        if (command.OutputMediaId == Guid.Empty)
            return VideoRepoSupport.Invalid("outputMediaId cannot be an empty guid.");
        if (command.ThumbnailMediaId == Guid.Empty)
            return VideoRepoSupport.Invalid("thumbnailMediaId cannot be an empty guid.");

        if (command.OutputMediaId is null)
        {
            var existingJob = await FetchWorkerJobAsync(jobId, ct);
            if (existingJob is null)
                return VideoRepoSupport.NotFound("Render job not found.");
            if (!string.Equals(existingJob.JobType, RenderJobTypes.PreviewFrame, StringComparison.Ordinal))
                return VideoRepoSupport.Invalid($"outputMediaId is required for '{existingJob.JobType}' render jobs.");
        }

        var workerId = command.WorkerId.Trim();
        var localProjectPath = VideoRepoSupport.TrimOrNull(command.LocalProjectPath);

        if (!db.Database.IsRelational())
            return VideoRepoSupport.NotFound("Render job not found.");

        try
        {
            var rows = await db.RenderJobs
                .FromSqlInterpolated(
                    $"SELECT * FROM geek_video.complete_render_job({jobId}, {workerId}, {command.OutputMediaId}, {command.ThumbnailMediaId}, {command.DurationMs}, {localProjectPath})")
                .IgnoreQueryFilters()
                .AsNoTracking()
                .ToListAsync(ct);

            var row = rows.FirstOrDefault();
            if (row is not null)
                return Ok(VideoRepoSupport.ToRenderJobDto(row));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidParameterValue)
        {
            return VideoRepoSupport.Invalid(ex.MessageText);
        }

        var existing = await FetchWorkerJobAsync(jobId, ct);
        return existing is null
            ? VideoRepoSupport.NotFound("Render job not found.")
            : VideoRepoSupport.Conflict(
                $"Worker '{workerId}' cannot complete job {jobId} in status '{existing.Status}'.",
                VideoFailureCodes.LockLost);
    }

    [HttpPost("worker/jobs/{jobId:guid}/fail")]
    public async Task<IActionResult> Fail(Guid jobId, [FromBody] FailRenderJobCommand? command, CancellationToken ct)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.WorkerId))
            return VideoRepoSupport.Invalid("workerId is required.");
        if (string.IsNullOrWhiteSpace(command.ErrorMessage))
            return VideoRepoSupport.Invalid("errorMessage is required.");

        var workerId = command.WorkerId.Trim();
        var errorMessage = command.ErrorMessage.Trim();

        if (!db.Database.IsRelational())
            return VideoRepoSupport.NotFound("Render job not found.");

        var rows = await db.RenderJobs
            .FromSqlInterpolated($"SELECT * FROM geek_video.fail_render_job({jobId}, {workerId}, {errorMessage})")
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(ct);

        var row = rows.FirstOrDefault();
        if (row is not null)
            return Ok(VideoRepoSupport.ToRenderJobDto(row));

        var existing = await FetchWorkerJobAsync(jobId, ct);
        return existing is null
            ? VideoRepoSupport.NotFound("Render job not found.")
            : VideoRepoSupport.Conflict(
                $"Worker '{workerId}' cannot fail job {jobId} in status '{existing.Status}'.",
                VideoFailureCodes.LockLost);
    }

    // ----- Cross-workspace billing outbox endpoints (SECURITY DEFINER SQL functions) -----

    [HttpPost("billing-outbox/enqueue")]
    public async Task<IActionResult> EnqueueBillingOutbox([FromBody] EnqueueBillingOutboxEventCommand? command, CancellationToken ct)
    {
        if (command is null)
            return VideoRepoSupport.Invalid("A billing outbox event payload is required.");
        if (command.WorkspaceId == Guid.Empty)
            return VideoRepoSupport.Invalid("workspaceId is required.");
        if (command.RenderJobId == Guid.Empty)
            return VideoRepoSupport.Invalid("renderJobId is required.");
        if (string.IsNullOrWhiteSpace(command.EventType))
            return VideoRepoSupport.Invalid("eventType is required.");
        if (string.IsNullOrWhiteSpace(command.Subject))
            return VideoRepoSupport.Invalid("subject is required.");
        if (!IsJsonObject(command.PayloadJson))
            return VideoRepoSupport.Invalid("payloadJson must be a valid JSON object.");

        var eventId = command.EventId is { } provided && provided != Guid.Empty ? provided : Guid.NewGuid();
        var eventType = command.EventType.Trim();
        var subject = command.Subject.Trim();
        var payloadJson = command.PayloadJson.Trim();

        if (db.Database.IsRelational())
        {
            try
            {
                var rows = await db.BillingOutboxEvents
                    .FromSqlInterpolated(
                        $"SELECT * FROM geek_video.enqueue_billing_outbox_event({eventId}, {command.WorkspaceId}, {command.RenderJobId}, {eventType}, {subject}, CAST({payloadJson} AS jsonb))")
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .ToListAsync(ct);

                var row = rows.FirstOrDefault();
                return row is null
                    ? VideoRepoSupport.Invalid("Billing outbox event could not be enqueued.")
                    : Ok(VideoRepoSupport.ToBillingOutboxDto(row));
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidParameterValue)
            {
                return VideoRepoSupport.Invalid(ex.MessageText);
            }
        }

        var existing = await db.BillingOutboxEvents
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.RenderJobId == command.RenderJobId, ct);
        if (existing is not null)
            return Ok(VideoRepoSupport.ToBillingOutboxDto(existing));

        var now = DateTime.UtcNow;
        var created = new BillingOutboxEventRow
        {
            Id = eventId,
            WorkspaceId = command.WorkspaceId,
            RenderJobId = command.RenderJobId,
            EventType = eventType,
            Subject = subject,
            PayloadJson = payloadJson,
            Status = BillingOutboxStatuses.Pending,
            Attempts = 0,
            NextAttemptAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var prevWorkspace = tenant.WorkspaceId;
        try
        {
            tenant.WorkspaceId = command.WorkspaceId;
            db.BillingOutboxEvents.Add(created);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            tenant.WorkspaceId = prevWorkspace;
        }

        return Ok(VideoRepoSupport.ToBillingOutboxDto(created));
    }

    [HttpPost("billing-outbox/claim")]
    public async Task<IActionResult> ClaimBillingOutbox([FromBody] ClaimPendingBillingOutboxCommand? command, CancellationToken ct)
    {
        var limit = Math.Clamp(command?.Limit ?? 20, 1, 50);
        var leaseSeconds = Math.Clamp(command?.LeaseSeconds ?? 60, 15, 3600);

        if (db.Database.IsRelational())
        {
            var rows = await db.BillingOutboxEvents
                .FromSqlInterpolated($"SELECT * FROM geek_video.claim_pending_billing_outbox_events({limit}, {leaseSeconds})")
                .IgnoreQueryFilters()
                .AsNoTracking()
                .ToListAsync(ct);

            return Ok(rows.Select(VideoRepoSupport.ToBillingOutboxDto).ToList());
        }

        var now = DateTime.UtcNow;
        var due = await db.BillingOutboxEvents
            .IgnoreQueryFilters()
            .Where(x => x.Status == BillingOutboxStatuses.Pending && x.NextAttemptAt <= now)
            .OrderBy(x => x.NextAttemptAt)
            .ThenBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Take(limit)
            .ToListAsync(ct);

        var prevWorkspace = tenant.WorkspaceId;
        try
        {
            foreach (var row in due)
            {
                tenant.WorkspaceId = row.WorkspaceId;
                row.NextAttemptAt = now.AddSeconds(leaseSeconds);
                row.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
            }
        }
        finally
        {
            tenant.WorkspaceId = prevWorkspace;
        }

        return Ok(due.Select(VideoRepoSupport.ToBillingOutboxDto).ToList());
    }

    [HttpPost("billing-outbox/{eventId:guid}/delivered")]
    public async Task<IActionResult> MarkBillingOutboxDelivered(Guid eventId, CancellationToken ct)
    {
        if (eventId == Guid.Empty)
            return VideoRepoSupport.Invalid("eventId is required.");

        if (db.Database.IsRelational())
        {
            var rows = await db.BillingOutboxEvents
                .FromSqlInterpolated($"SELECT * FROM geek_video.mark_billing_outbox_delivered({eventId})")
                .IgnoreQueryFilters()
                .AsNoTracking()
                .ToListAsync(ct);

            var row = rows.FirstOrDefault();
            return row is null
                ? VideoRepoSupport.NotFound("Billing outbox event not found.")
                : Ok(VideoRepoSupport.ToBillingOutboxDto(row));
        }

        var existing = await db.BillingOutboxEvents
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == eventId, ct);
        if (existing is null)
            return VideoRepoSupport.NotFound("Billing outbox event not found.");

        var now = DateTime.UtcNow;
        var prevWorkspace = tenant.WorkspaceId;
        try
        {
            tenant.WorkspaceId = existing.WorkspaceId;
            existing.Status = BillingOutboxStatuses.Delivered;
            existing.DeliveredAt ??= now;
            existing.LastError = null;
            existing.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            tenant.WorkspaceId = prevWorkspace;
        }

        return Ok(VideoRepoSupport.ToBillingOutboxDto(existing));
    }

    [HttpPost("billing-outbox/{eventId:guid}/failed")]
    public async Task<IActionResult> MarkBillingOutboxFailed(
        Guid eventId,
        [FromBody] MarkBillingOutboxFailedCommand? command,
        CancellationToken ct)
    {
        if (eventId == Guid.Empty)
            return VideoRepoSupport.Invalid("eventId is required.");
        if (command is null || string.IsNullOrWhiteSpace(command.Error))
            return VideoRepoSupport.Invalid("error is required.");

        var error = command.Error.Trim();
        if (error.Length > 2000)
            error = error[..2000];
        var nextAttemptUtc = command.NextAttemptAt.UtcDateTime;

        if (db.Database.IsRelational())
        {
            var rows = await db.BillingOutboxEvents
                .FromSqlInterpolated(
                    $"SELECT * FROM geek_video.mark_billing_outbox_failed({eventId}, {error}, {nextAttemptUtc}, {command.DeadLetter})")
                .IgnoreQueryFilters()
                .AsNoTracking()
                .ToListAsync(ct);

            var row = rows.FirstOrDefault();
            return row is null
                ? VideoRepoSupport.NotFound("Billing outbox event not found or already delivered.")
                : Ok(VideoRepoSupport.ToBillingOutboxDto(row));
        }

        var existing = await db.BillingOutboxEvents
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == eventId, ct);
        if (existing is null || existing.Status == BillingOutboxStatuses.Delivered)
            return VideoRepoSupport.NotFound("Billing outbox event not found or already delivered.");

        var now = DateTime.UtcNow;
        var prevWorkspace = tenant.WorkspaceId;
        try
        {
            tenant.WorkspaceId = existing.WorkspaceId;
            existing.Attempts += 1;
            existing.LastError = error;
            existing.Status = command.DeadLetter ? BillingOutboxStatuses.DeadLetter : BillingOutboxStatuses.Pending;
            if (!command.DeadLetter)
                existing.NextAttemptAt = nextAttemptUtc;
            existing.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            tenant.WorkspaceId = prevWorkspace;
        }

        return Ok(VideoRepoSupport.ToBillingOutboxDto(existing));
    }

    [HttpGet("billing-outbox/next-attempt")]
    public async Task<IActionResult> GetNextBillingOutboxAttempt(CancellationToken ct)
    {
        DateTime? nextAttemptUtc;
        if (db.Database.IsRelational())
        {
            var conn = db.Database.GetDbConnection();
            var tx = db.Database.CurrentTransaction?.GetDbTransaction();
            nextAttemptUtc = await conn.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
                "SELECT geek_video.get_next_billing_outbox_attempt_at()",
                transaction: tx,
                cancellationToken: ct));
        }
        else
        {
            nextAttemptUtc = await db.BillingOutboxEvents
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(x => x.Status == BillingOutboxStatuses.Pending)
                .Select(x => (DateTime?)x.NextAttemptAt)
                .MinAsync(ct);
        }

        return Ok(new BillingOutboxNextAttemptDto(VideoRepoSupport.ToUtcOffset(nextAttemptUtc)));
    }

    private async Task<TenantRenderUsageDto> ComputeRenderUsageAsync(Guid workspaceId, DateTime nowUtc, CancellationToken ct)
    {
        var utcDayStart = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, DateTimeKind.Utc);
        var utcMonthStart = new DateTime(nowUtc.Year, nowUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var quota = await db.TenantRenderQuotas
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId, ct);

        var activeJobs = await db.RenderJobs
            .AsNoTracking()
            .CountAsync(x => NonTerminalJobStatuses.Contains(x.Status), ct);

        var rendersToday = await db.RenderJobs
            .AsNoTracking()
            .CountAsync(x => x.CreatedAt >= utcDayStart && x.Status != RenderJobStatuses.Cancelled, ct);

        var rendersThisMonth = await db.RenderJobs
            .AsNoTracking()
            .CountAsync(x => x.CreatedAt >= utcMonthStart && x.Status != RenderJobStatuses.Cancelled, ct);

        return new TenantRenderUsageDto(
            WorkspaceId: workspaceId,
            ActiveJobs: activeJobs,
            RendersToday: rendersToday,
            RendersThisMonth: rendersThisMonth,
            MaxConcurrentJobs: quota?.MaxConcurrentJobs ?? VideoQuotaRules.DefaultMaxConcurrentJobs,
            DailyRenderLimit: quota?.DailyRenderLimit ?? VideoQuotaRules.DefaultDailyRenderLimit,
            MonthlyRenderLimit: quota?.MonthlyRenderLimit ?? VideoQuotaRules.DefaultMonthlyRenderLimit,
            QuotaUpdatedAt: VideoRepoSupport.ToUtcOffset(quota?.UpdatedAt));
    }

    private static bool IsJsonObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<RenderJobRow?> FetchWorkerJobAsync(Guid jobId, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
            return await db.RenderJobs.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct);

        var rows = await db.RenderJobs
            .FromSqlInterpolated($"SELECT * FROM geek_video.get_render_job_for_worker({jobId})")
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(ct);
        return rows.FirstOrDefault();
    }
}
