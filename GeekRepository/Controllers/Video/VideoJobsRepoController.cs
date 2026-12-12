using GeekApplication.Models.Video;
using GeekRepository.Auth;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Video;
using GeekRepository.Infrastructure.Video;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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

        var now = DateTime.UtcNow;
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
