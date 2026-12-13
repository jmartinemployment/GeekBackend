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

/// <summary>repo/video/projects/* — workspace-scoped video projects, storyboards, and Shorts.</summary>
[ApiController]
[Route("repo/video")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class VideoProjectsRepoController(VideoDbContext db, VideoTenant tenant) : ControllerBase
{
    [HttpGet("projects")]
    public async Task<IActionResult> ListProjects([FromQuery] string? status, CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;

        var query = db.VideoProjects.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalized = status.Trim();
            if (!VideoProjectStatuses.IsKnown(normalized))
                return VideoRepoSupport.Invalid("Unknown project status.");
            query = query.Where(x => x.Status == normalized);
        }

        var rows = await query
            .OrderByDescending(x => x.UpdatedAt)
            .ThenBy(x => x.Id)
            .ToListAsync(ct);

        return Ok(rows.Select(VideoRepoSupport.ToProjectDto).ToList());
    }

    [HttpGet("projects/{projectId:guid}")]
    public async Task<IActionResult> GetProject(Guid projectId, CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;

        var row = await db.VideoProjects.AsNoTracking().FirstOrDefaultAsync(x => x.Id == projectId, ct);
        return row is null
            ? VideoRepoSupport.NotFound("Video project not found.")
            : Ok(VideoRepoSupport.ToProjectDto(row));
    }

    [HttpPost("projects")]
    public async Task<IActionResult> CreateProject([FromBody] CreateVideoProjectCommand? command, CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;
        if (command is null)
            return VideoRepoSupport.Invalid("A video project payload is required.");

        if (!VideoSourceTypes.IsKnown(command.SourceType))
            return VideoRepoSupport.Invalid("Invalid video sourceType.");
        if (!VideoContentAngles.IsKnown(command.ContentAngle))
            return VideoRepoSupport.Invalid("Invalid contentAngle.");

        var title = command.SourceTitle?.Trim() ?? "";
        if (title.Length is 0 or > 300)
            return VideoRepoSupport.Invalid("sourceTitle must be 1 to 300 characters.");
        if (command.DurationMs is < 0)
            return VideoRepoSupport.Invalid("durationMs cannot be negative.");
        if (command.ThumbnailMediaId == Guid.Empty)
            return VideoRepoSupport.Invalid("thumbnailMediaId cannot be an empty guid.");

        var status = VideoProjectStatuses.Draft;
        if (command.Status is not null)
        {
            var normalizedStatus = command.Status.Trim();
            if (!VideoProjectStatuses.IsKnown(normalizedStatus))
                return VideoRepoSupport.Invalid("Invalid project status.");
            status = normalizedStatus;
        }

        var now = DateTime.UtcNow;
        var row = new VideoProjectRow
        {
            Id = Guid.NewGuid(),
            SourceType = command.SourceType,
            RagProjectId = command.RagProjectId,
            SourcePageId = VideoRepoSupport.TrimOrNull(command.SourcePageId),
            SourceUrl = VideoRepoSupport.TrimOrNull(command.SourceUrl),
            SourceTitle = title,
            ContentAngle = command.ContentAngle,
            Status = status,
            Version = 1,
            LongFormMediaId = command.LongFormMediaId,
            ThumbnailMediaId = command.ThumbnailMediaId,
            DurationMs = command.DurationMs,
            CreatedByUserId = command.CreatedByUserId,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.VideoProjects.Add(row);
        await db.SaveChangesAsync(ct);

        return Created($"/repo/video/projects/{row.Id}", VideoRepoSupport.ToProjectDto(row));
    }

    [HttpPatch("projects/{projectId:guid}")]
    [HttpPut("projects/{projectId:guid}")]
    public async Task<IActionResult> UpdateProject(
        Guid projectId,
        [FromBody] UpdateVideoProjectCommand? command,
        CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;
        if (command is null)
            return VideoRepoSupport.Invalid("An update payload is required.");

        var row = await db.VideoProjects.FirstOrDefaultAsync(x => x.Id == projectId, ct);
        if (row is null)
            return VideoRepoSupport.NotFound("Video project not found.");

        if (command.ExpectedVersion != row.Version)
            return VideoRepoSupport.Conflict(
                $"Project version mismatch (expected {command.ExpectedVersion}, current {row.Version}).");

        if (command.SourceTitle is not null)
        {
            var title = command.SourceTitle.Trim();
            if (title.Length is 0 or > 300)
                return VideoRepoSupport.Invalid("sourceTitle must be 1 to 300 characters.");
            row.SourceTitle = title;
        }

        if (command.ContentAngle is not null)
        {
            if (!VideoContentAngles.IsKnown(command.ContentAngle))
                return VideoRepoSupport.Invalid("Invalid contentAngle.");
            row.ContentAngle = command.ContentAngle;
        }

        if (command.Status is not null)
        {
            if (!VideoProjectStatuses.IsKnown(command.Status))
                return VideoRepoSupport.Invalid("Invalid project status.");
            row.Status = command.Status;
        }

        if (command.DurationMs is < 0)
            return VideoRepoSupport.Invalid("durationMs cannot be negative.");

        if (command.SourceUrl is not null) row.SourceUrl = VideoRepoSupport.TrimOrNull(command.SourceUrl);
        if (command.LongFormMediaId is { } longFormId) row.LongFormMediaId = longFormId;
        if (command.ThumbnailMediaId is { } thumbId) row.ThumbnailMediaId = thumbId;
        if (command.DurationMs is { } durationMs) row.DurationMs = durationMs;
        if (command.LocalProjectPath is not null) row.LocalProjectPath = VideoRepoSupport.TrimOrNull(command.LocalProjectPath);
        if (command.YouTubeDraftId is { } ytDraftId) row.YoutubeDraftId = ytDraftId;
        if (command.YouTubePostId is { } ytPostId) row.YoutubePostId = ytPostId;
        if (command.YouTubeUrl is not null)
        {
            var trimmedUrl = command.YouTubeUrl.Trim();
            if (trimmedUrl.Length > 0
                && (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                return VideoRepoSupport.Invalid("youtubeUrl must be an absolute http or https URL.");
            }
            row.YoutubeUrl = trimmedUrl.Length == 0 ? null : trimmedUrl;
        }

        db.Entry(row).Property(x => x.Version).OriginalValue = command.ExpectedVersion;
        row.Version += 1;
        row.UpdatedAt = DateTime.UtcNow;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return VideoRepoSupport.Conflict("Project was modified concurrently. Re-read and retry.");
        }

        return Ok(VideoRepoSupport.ToProjectDto(row));
    }

    [HttpPost("projects/{projectId:guid}/youtube")]
    public async Task<IActionResult> SetProjectYouTube(
        Guid projectId,
        [FromBody] SetVideoProjectYouTubeCommand? command,
        CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;
        if (command is null)
            return VideoRepoSupport.Invalid("A YouTube link payload is required.");

        var row = await db.VideoProjects.FirstOrDefaultAsync(x => x.Id == projectId, ct);
        if (row is null)
            return VideoRepoSupport.NotFound("Video project not found.");

        if (command.YouTubeUrl is not null)
        {
            var trimmed = command.YouTubeUrl.Trim();
            if (trimmed.Length > 0
                && (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                return VideoRepoSupport.Invalid("youtubeUrl must be an absolute http or https URL.");
            }
            row.YoutubeUrl = trimmed.Length == 0 ? null : trimmed;
        }

        if (command.YouTubeDraftId is { } draftId) row.YoutubeDraftId = draftId;
        if (command.YouTubePostId is { } postId) row.YoutubePostId = postId;

        row.Version += 1;
        row.UpdatedAt = DateTime.UtcNow;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return VideoRepoSupport.Conflict("Project was modified concurrently while updating YouTube fields.");
        }

        return Ok(VideoRepoSupport.ToProjectDto(row));
    }

    [HttpDelete("projects/{projectId:guid}")]
    public async Task<IActionResult> DeleteProject(Guid projectId, CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;

        var row = await db.VideoProjects.FirstOrDefaultAsync(x => x.Id == projectId, ct);
        if (row is null)
            return VideoRepoSupport.NotFound("Video project not found.");

        if (!db.Database.IsRelational())
        {
            var jobs = await db.RenderJobs.Where(x => x.VideoProjectId == projectId).ToListAsync(ct);
            if (jobs.Count > 0) db.RenderJobs.RemoveRange(jobs);
            var shorts = await db.VideoShorts.Where(x => x.VideoProjectId == projectId).ToListAsync(ct);
            if (shorts.Count > 0) db.VideoShorts.RemoveRange(shorts);
            var board = await db.VideoStoryboards.FirstOrDefaultAsync(x => x.VideoProjectId == projectId, ct);
            if (board is not null) db.VideoStoryboards.Remove(board);
        }

        db.VideoProjects.Remove(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return VideoRepoSupport.Conflict("Video project was modified or deleted concurrently. Re-read and retry.");
        }

        return Ok(true);
    }

    [HttpGet("projects/{projectId:guid}/storyboard")]
    public async Task<IActionResult> GetStoryboard(Guid projectId, CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;

        var row = await db.VideoStoryboards.AsNoTracking()
            .FirstOrDefaultAsync(x => x.VideoProjectId == projectId, ct);
        return row is null
            ? VideoRepoSupport.NotFound("Storyboard not found.")
            : Ok(VideoRepoSupport.ToStoryboardDto(row));
    }

    [HttpPut("projects/{projectId:guid}/storyboard")]
    [HttpPatch("projects/{projectId:guid}/storyboard")]
    public async Task<IActionResult> UpsertStoryboard(
        Guid projectId,
        [FromBody] UpsertVideoStoryboardCommand? command,
        CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;
        if (command is null)
            return VideoRepoSupport.Invalid("A storyboard payload is required.");

        var project = await db.VideoProjects.FirstOrDefaultAsync(x => x.Id == projectId, ct);
        if (project is null)
            return VideoRepoSupport.NotFound("Video project not found.");

        var title = command.Title?.Trim() ?? "";
        if (title.Length is 0 or > 300)
            return VideoRepoSupport.Invalid("Storyboard title must be 1 to 300 characters.");

        var aspectRatio = string.IsNullOrWhiteSpace(command.AspectRatio)
            ? VideoAspectRatios.Landscape16x9
            : command.AspectRatio.Trim();
        if (!VideoAspectRatios.IsKnown(aspectRatio))
            return VideoRepoSupport.Invalid("Invalid storyboard aspectRatio.");

        var fps = command.Fps ?? VideoBrandRules.DefaultFps;
        if (fps is <= 0 or > 120)
            return VideoRepoSupport.Invalid("fps must be between 1 and 120.");

        if (command.ProjectStatus is not null && !VideoProjectStatuses.IsKnown(command.ProjectStatus))
            return VideoRepoSupport.Invalid("Invalid projectStatus.");
        if (VideoBrandRules.StoryboardScenesProblem(command.Scenes) is { } sceneProblem)
            return VideoRepoSupport.Invalid(sceneProblem);

        var voiceId = string.IsNullOrWhiteSpace(command.VoiceId)
            ? VideoBrandRules.DefaultVoiceId
            : command.VoiceId.Trim();
        var canvasColor = string.IsNullOrWhiteSpace(command.CanvasColor)
            ? VideoBrandRules.DefaultCanvasColor
            : command.CanvasColor.Trim();

        var tagsJson = VideoRepoSupport.SerializeJson(command.Tags ?? []);
        var scenesJson = VideoRepoSupport.SerializeJson(command.Scenes ?? []);
        var guardrailJson = VideoRepoSupport.SerializeJson(command.GuardrailReport ?? GuardrailReportDto.Empty);
        var now = DateTime.UtcNow;

        var row = await db.VideoStoryboards.FirstOrDefaultAsync(x => x.VideoProjectId == projectId, ct);
        if (row is null)
        {
            if (command.ExpectedVersion is not (0 or 1))
                return VideoRepoSupport.Conflict(
                    $"Storyboard version mismatch (expected {command.ExpectedVersion}, no storyboard exists yet).");

            row = new VideoStoryboardRow
            {
                Id = Guid.NewGuid(),
                VideoProjectId = projectId,
                Title = title,
                Description = command.Description ?? "",
                TagsJson = tagsJson,
                VoiceId = voiceId,
                CanvasColor = canvasColor,
                AspectRatio = aspectRatio,
                Fps = fps,
                ScenesJson = scenesJson,
                GuardrailReportJson = guardrailJson,
                Version = 1,
                UpdatedAt = now,
            };
            db.VideoStoryboards.Add(row);
        }
        else
        {
            if (command.ExpectedVersion != row.Version)
                return VideoRepoSupport.Conflict(
                    $"Storyboard version mismatch (expected {command.ExpectedVersion}, current {row.Version}).");

            db.Entry(row).Property(x => x.Version).OriginalValue = command.ExpectedVersion;
            row.Title = title;
            row.Description = command.Description ?? "";
            row.TagsJson = tagsJson;
            row.VoiceId = voiceId;
            row.CanvasColor = canvasColor;
            row.AspectRatio = aspectRatio;
            row.Fps = fps;
            row.ScenesJson = scenesJson;
            row.GuardrailReportJson = guardrailJson;
            row.Version += 1;
            row.UpdatedAt = now;
        }

        if (command.ProjectStatus is not null)
        {
            project.Status = command.ProjectStatus;
            project.UpdatedAt = now;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return VideoRepoSupport.Conflict("Storyboard was modified concurrently. Re-read and retry.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return VideoRepoSupport.Conflict("Storyboard was already created concurrently.");
        }

        return Ok(VideoRepoSupport.ToStoryboardDto(row));
    }

    [HttpGet("projects/{projectId:guid}/shorts")]
    public async Task<IActionResult> ListShorts(Guid projectId, CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;

        if (!await db.VideoProjects.AsNoTracking().AnyAsync(x => x.Id == projectId, ct))
            return VideoRepoSupport.NotFound("Video project not found.");

        var rows = await db.VideoShorts.AsNoTracking()
            .Where(x => x.VideoProjectId == projectId)
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .ToListAsync(ct);

        return Ok(rows.Select(VideoRepoSupport.ToShortDto).ToList());
    }

    [HttpGet("projects/{projectId:guid}/shorts/{shortId:guid}")]
    public async Task<IActionResult> GetShort(Guid projectId, Guid shortId, CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;

        var row = await db.VideoShorts.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == shortId && x.VideoProjectId == projectId, ct);
        return row is null
            ? VideoRepoSupport.NotFound("Video Short not found.")
            : Ok(VideoRepoSupport.ToShortDto(row));
    }

    [HttpPost("projects/{projectId:guid}/shorts")]
    public async Task<IActionResult> CreateShort(
        Guid projectId,
        [FromBody] CreateVideoShortCommand? command,
        CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;
        if (command is null)
            return VideoRepoSupport.Invalid("A Short payload is required.");

        if (!await db.VideoProjects.AsNoTracking().AnyAsync(x => x.Id == projectId, ct))
            return VideoRepoSupport.NotFound("Video project not found.");

        var title = command.Title?.Trim() ?? "";
        if (title.Length is 0 or > 300)
            return VideoRepoSupport.Invalid("Short title must be 1 to 300 characters.");
        if (!VideoShortSourceModes.IsKnown(command.SourceMode))
            return VideoRepoSupport.Invalid("Invalid sourceMode.");
        if (!VideoShortCropModes.IsKnown(command.CropMode))
            return VideoRepoSupport.Invalid("Invalid cropMode.");
        if (RangeProblem(command.StartMs, command.EndMs) is { } rangeError)
            return VideoRepoSupport.Invalid(rangeError);
        if (command.DurationMs is < 0)
            return VideoRepoSupport.Invalid("durationMs cannot be negative.");
        if (command.OutputMediaId == Guid.Empty)
            return VideoRepoSupport.Invalid("outputMediaId cannot be an empty guid.");

        var status = VideoShortStatuses.Planned;
        if (command.Status is not null)
        {
            var normalizedStatus = command.Status.Trim();
            if (!VideoShortStatuses.IsKnown(normalizedStatus))
                return VideoRepoSupport.Invalid("Invalid Short status.");
            status = normalizedStatus;
        }

        var startMs = command.StartMs;
        var endMs = command.EndMs;
        if (startMs is null && endMs is null && command.DurationMs is > 0)
        {
            startMs = 0;
            endMs = command.DurationMs;
        }

        var now = TruncateToMicroseconds(DateTime.UtcNow);
        var row = new VideoShortRow
        {
            Id = Guid.NewGuid(),
            VideoProjectId = projectId,
            Title = title,
            HookText = command.HookText?.Trim() ?? "",
            SourceMode = command.SourceMode,
            SceneIdsJson = VideoRepoSupport.SerializeJson(command.SceneIds ?? []),
            StartMs = startMs,
            EndMs = endMs,
            CropMode = command.CropMode,
            CaptionStyle = string.IsNullOrWhiteSpace(command.CaptionStyle) ? "word_highlight" : command.CaptionStyle.Trim(),
            CtaText = VideoRepoSupport.TrimOrNull(command.CtaText),
            OutputMediaId = command.OutputMediaId,
            Status = status,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.VideoShorts.Add(row);
        await db.SaveChangesAsync(ct);

        return Created($"/repo/video/projects/{projectId}/shorts/{row.Id}", VideoRepoSupport.ToShortDto(row));
    }

    [HttpPatch("projects/{projectId:guid}/shorts/{shortId:guid}")]
    [HttpPut("projects/{projectId:guid}/shorts/{shortId:guid}")]
    public async Task<IActionResult> UpdateShort(
        Guid projectId,
        Guid shortId,
        [FromBody] UpdateVideoShortCommand? command,
        CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;
        if (command is null)
            return VideoRepoSupport.Invalid("A Short update payload is required.");

        var row = await db.VideoShorts
            .FirstOrDefaultAsync(x => x.Id == shortId && x.VideoProjectId == projectId, ct);
        if (row is null)
            return VideoRepoSupport.NotFound("Video Short not found.");

        var originalUpdatedAt = row.UpdatedAt;
        if (command.ExpectedUpdatedAt is { } expectedUpdatedAt)
        {
            var currentMicros = DateTime.SpecifyKind(originalUpdatedAt, DateTimeKind.Utc).Ticks / 10;
            var expectedMicros = expectedUpdatedAt.UtcTicks / 10;
            if (currentMicros != expectedMicros)
                return VideoRepoSupport.Conflict("Video Short was modified concurrently. Re-read and retry.");
        }

        if (command.Title is not null)
        {
            var title = command.Title.Trim();
            if (title.Length is 0 or > 300)
                return VideoRepoSupport.Invalid("Short title must be 1 to 300 characters.");
            row.Title = title;
        }

        if (command.HookText is not null) row.HookText = command.HookText.Trim();
        if (command.SceneIds is not null) row.SceneIdsJson = VideoRepoSupport.SerializeJson(command.SceneIds);

        var nextStart = command.StartMs ?? row.StartMs;
        var nextEnd = command.EndMs ?? row.EndMs;
        if ((command.StartMs.HasValue || command.EndMs.HasValue) && RangeProblem(nextStart, nextEnd) is { } rangeError)
            return VideoRepoSupport.Invalid(rangeError);
        row.StartMs = nextStart;
        row.EndMs = nextEnd;

        if (command.CropMode is not null)
        {
            if (!VideoShortCropModes.IsKnown(command.CropMode))
                return VideoRepoSupport.Invalid("Invalid cropMode.");
            row.CropMode = command.CropMode;
        }

        if (command.CaptionStyle is not null)
        {
            var style = command.CaptionStyle.Trim();
            if (style.Length == 0)
                return VideoRepoSupport.Invalid("captionStyle cannot be empty.");
            row.CaptionStyle = style;
        }

        if (command.CtaText is not null) row.CtaText = VideoRepoSupport.TrimOrNull(command.CtaText);

        if (command.Status is not null)
        {
            if (!VideoShortStatuses.IsKnown(command.Status))
                return VideoRepoSupport.Invalid("Invalid Short status.");
            row.Status = command.Status;
        }

        if (command.OutputMediaId == Guid.Empty)
            return VideoRepoSupport.Invalid("outputMediaId cannot be an empty guid.");
        if (command.OutputMediaId is { } outputMediaId)
            row.OutputMediaId = outputMediaId;

        var nextUpdated = TruncateToMicroseconds(DateTime.UtcNow);
        if (nextUpdated <= originalUpdatedAt)
            nextUpdated = DateTime.SpecifyKind(originalUpdatedAt, DateTimeKind.Utc).AddTicks(10);

        db.Entry(row).Property(x => x.UpdatedAt).OriginalValue = originalUpdatedAt;
        row.UpdatedAt = nextUpdated;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return VideoRepoSupport.Conflict("Video Short was modified concurrently. Re-read and retry.");
        }

        return Ok(VideoRepoSupport.ToShortDto(row));
    }

    [HttpDelete("projects/{projectId:guid}/shorts/{shortId:guid}")]
    public async Task<IActionResult> DeleteShort(Guid projectId, Guid shortId, CancellationToken ct)
    {
        if (!HasWorkspace(out var refusal)) return refusal!;

        var row = await db.VideoShorts
            .FirstOrDefaultAsync(x => x.Id == shortId && x.VideoProjectId == projectId, ct);
        if (row is null)
            return VideoRepoSupport.NotFound("Video Short not found.");

        if (!db.Database.IsRelational())
        {
            var jobs = await db.RenderJobs.Where(x => x.VideoShortId == shortId).ToListAsync(ct);
            if (jobs.Count > 0) db.RenderJobs.RemoveRange(jobs);
        }

        db.VideoShorts.Remove(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return VideoRepoSupport.Conflict("Video Short was modified or deleted concurrently. Re-read and retry.");
        }

        return Ok(true);
    }

    private bool HasWorkspace(out IActionResult? refusal)
    {
        if (tenant.WorkspaceId is { } workspaceId && workspaceId != Guid.Empty)
        {
            refusal = null;
            return true;
        }

        refusal = VideoRepoSupport.Invalid($"{VideoTenantMiddleware.Header} is required.");
        return false;
    }

    private static string? RangeProblem(int? startMs, int? endMs)
    {
        if (startMs is null && endMs is null) return null;
        if (startMs is null || endMs is null) return "startMs and endMs must both be provided together.";
        if (startMs < 0) return "startMs cannot be negative.";
        if (endMs <= startMs) return "endMs must be greater than startMs.";
        return null;
    }

    private static DateTime TruncateToMicroseconds(DateTime value) =>
        new((value.ToUniversalTime().Ticks / 10) * 10, DateTimeKind.Utc);
}
