using GeekApplication.Interfaces.Assessment;
using GeekApplication.Models.Assessment;
using GeekApplication.Results;
using GeekRepository.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GeekRepository.Repositories.Assessment;

public sealed class AssessmentRepository(
    AssessmentDbContext db,
    TimeProvider time,
    ILogger<AssessmentRepository> logger) : IAssessmentStore
{
    public async Task<Result<AssessmentSubmissionRecord>> CreateSubmissionAsync(
        CreateAssessmentSubmissionCommand command,
        CancellationToken ct = default)
    {
        if (command is null)
            return Result<AssessmentSubmissionRecord>.Failure("Submission command is required.", "invalid_request");

        var now = time.GetUtcNow();
        var row = new AssessmentSubmissionRow
        {
            Id = Guid.NewGuid(),
            CreatedAt = now,
            SourceChannel = string.IsNullOrWhiteSpace(command.SourceChannel) ? "direct" : command.SourceChannel.Trim(),
            CampaignOrVideoId = string.IsNullOrWhiteSpace(command.CampaignOrVideoId) ? null : command.CampaignOrVideoId.Trim(),
            DeviceType = string.IsNullOrWhiteSpace(command.DeviceType) ? "unknown" : command.DeviceType.Trim(),
            BusinessName = string.IsNullOrWhiteSpace(command.BusinessName) ? null : command.BusinessName.Trim(),
            Department = command.Department.ToString(),
            AnswersJson = string.IsNullOrWhiteSpace(command.AnswersJson) ? "{}" : command.AnswersJson,
            ReadinessScore = Math.Clamp(command.ReadinessScore, 0, 100),
            ReadinessTier = command.ReadinessTier.ToString(),
            EstimatedMonthlySavingsUsd = Math.Max(0, command.EstimatedMonthlySavingsUsd),
            RecommendedTrack = command.RecommendedTrack.ToString(),
            UnsubscribeToken = Guid.NewGuid(),
            ClickedCta = false,
        };

        try
        {
            db.Submissions.Add(row);
            await db.SaveChangesAsync(ct);
            return Result<AssessmentSubmissionRecord>.Success(ToRecord(row));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to create assessment submission for department {Department}", command.Department);
            return Result<AssessmentSubmissionRecord>.Failure("Failed to create assessment submission.");
        }
    }

    public async Task<Result<AssessmentSubmissionRecord>> GetSubmissionAsync(
        Guid id,
        CancellationToken ct = default)
    {
        try
        {
            var row = await db.Submissions
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id, ct);

            return row is null
                ? Result<AssessmentSubmissionRecord>.NotFound($"Assessment submission '{id}' not found.")
                : Result<AssessmentSubmissionRecord>.Success(ToRecord(row));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load assessment submission {SubmissionId}", id);
            return Result<AssessmentSubmissionRecord>.Failure("Failed to load assessment submission.");
        }
    }

    public async Task<Result<IReadOnlyList<RecommendationOfferRecord>>> GetOffersAsync(
        MonetizationTrack track,
        AssessmentDepartment department,
        ReadinessTier tier,
        CancellationToken ct = default)
    {
        try
        {
            var trackName = track.ToString();
            var deptName = department.ToString();
            var tierName = tier.ToString();

            var rows = await db.RecommendationOffers
                .AsNoTracking()
                .Where(x => x.IsActive
                    && x.Track == trackName
                    && x.Department == deptName
                    && x.ReadinessTier == tierName)
                .OrderBy(x => x.SortOrder)
                .ThenBy(x => x.Slug)
                .ToListAsync(ct);

            return Result<IReadOnlyList<RecommendationOfferRecord>>.Success(
                rows.Select(ToRecord).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load offers for {Track}/{Department}/{Tier}", track, department, tier);
            return Result<IReadOnlyList<RecommendationOfferRecord>>.Failure("Failed to load recommendation offers.");
        }
    }

    public async Task<Result<IReadOnlyList<PromptTemplateRecord>>> GetPromptsAsync(
        AssessmentDepartment department,
        ReadinessTier tier,
        bool onScreenOnly = true,
        CancellationToken ct = default)
    {
        try
        {
            var deptName = department.ToString();
            var tierName = tier.ToString();

            var query = db.PromptTemplates
                .AsNoTracking()
                .Where(x => x.IsActive
                    && x.Department == deptName
                    && x.ReadinessTier == tierName);

            if (onScreenOnly)
                query = query.Where(x => x.IsOnScreen);

            var rows = await query
                .OrderBy(x => x.SortOrder)
                .ThenBy(x => x.Slug)
                .ToListAsync(ct);

            return Result<IReadOnlyList<PromptTemplateRecord>>.Success(
                rows.Select(ToRecord).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load prompt templates for {Department}/{Tier}", department, tier);
            return Result<IReadOnlyList<PromptTemplateRecord>>.Failure("Failed to load prompt templates.");
        }
    }

    public async Task<Result<bool>> HasActiveProprietarySaasAsync(
        AssessmentDepartment department,
        CancellationToken ct = default)
    {
        try
        {
            var deptName = department.ToString();
            var exists = await db.RecommendationOffers
                .AsNoTracking()
                .AnyAsync(x => x.IsActive
                    && x.Track == nameof(MonetizationTrack.ProprietarySaaS)
                    && x.Department == deptName, ct);

            return Result<bool>.Success(exists);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to check proprietary SaaS availability for {Department}", department);
            return Result<bool>.Failure("Failed to check proprietary SaaS availability.");
        }
    }

    public async Task<Result<bool>> TrackClickAsync(
        Guid submissionId,
        string offerSlug,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(offerSlug))
            return Result<bool>.Failure("Offer slug is required.", "invalid_request");

        try
        {
            var row = await db.Submissions.FirstOrDefaultAsync(x => x.Id == submissionId, ct);
            if (row is null)
                return Result<bool>.NotFound($"Assessment submission '{submissionId}' not found.");

            row.ClickedCta = true;
            row.ClickedOfferSlug = offerSlug.Trim();
            row.ClickedAt = time.GetUtcNow();

            await db.SaveChangesAsync(ct);
            return Result<bool>.Success(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to track CTA click for submission {SubmissionId}", submissionId);
            return Result<bool>.Failure("Failed to record CTA click.");
        }
    }

    public async Task<Result<AssessmentSubmissionRecord>> AttachEmailAsync(
        Guid submissionId,
        string email,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email))
            return Result<AssessmentSubmissionRecord>.Failure("Email address is required.", "invalid_request");

        try
        {
            var row = await db.Submissions.FirstOrDefaultAsync(x => x.Id == submissionId, ct);
            if (row is null)
                return Result<AssessmentSubmissionRecord>.NotFound($"Assessment submission '{submissionId}' not found.");

            row.Email = email.Trim();
            row.EmailCapturedAt ??= time.GetUtcNow();

            await db.SaveChangesAsync(ct);
            return Result<AssessmentSubmissionRecord>.Success(ToRecord(row));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to attach email for submission {SubmissionId}", submissionId);
            return Result<AssessmentSubmissionRecord>.Failure("Failed to attach email.");
        }
    }

    public async Task<Result<EmailDeliveryRecord>> RecordEmailDeliveryAsync(
        RecordEmailDeliveryCommand command,
        CancellationToken ct = default)
    {
        if (command is null)
            return Result<EmailDeliveryRecord>.Failure("Email delivery command is required.", "invalid_request");
        if (command.Step < 1)
            return Result<EmailDeliveryRecord>.Failure("Email delivery step must be >= 1.", "invalid_request");
        if (string.IsNullOrWhiteSpace(command.Status))
            return Result<EmailDeliveryRecord>.Failure("Email delivery status is required.", "invalid_request");

        try
        {
            var existing = await db.EmailDeliveries
                .FirstOrDefaultAsync(x => x.SubmissionId == command.SubmissionId && x.Step == command.Step, ct);

            if (existing is not null)
            {
                if (string.Equals(existing.Status, "sent", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(existing.Status, "scheduled", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(existing.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    return Result<EmailDeliveryRecord>.Success(ToRecord(existing));
                }

                existing.Status = command.Status.Trim();
                existing.ProviderMessageId = string.IsNullOrWhiteSpace(command.ProviderMessageId) ? null : command.ProviderMessageId.Trim();
                existing.ScheduledFor = command.ScheduledFor;
                await db.SaveChangesAsync(ct);
                return Result<EmailDeliveryRecord>.Success(ToRecord(existing));
            }

            var row = new EmailDeliveryRow
            {
                Id = Guid.NewGuid(),
                SubmissionId = command.SubmissionId,
                Step = command.Step,
                ScheduledFor = command.ScheduledFor,
                ProviderMessageId = string.IsNullOrWhiteSpace(command.ProviderMessageId) ? null : command.ProviderMessageId.Trim(),
                Status = command.Status.Trim(),
                CreatedAt = time.GetUtcNow(),
            };

            db.EmailDeliveries.Add(row);
            await db.SaveChangesAsync(ct);
            return Result<EmailDeliveryRecord>.Success(ToRecord(row));
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            var existing = await db.EmailDeliveries
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.SubmissionId == command.SubmissionId && x.Step == command.Step, ct);

            if (existing is not null)
                return Result<EmailDeliveryRecord>.Success(ToRecord(existing));

            logger.LogError(ex, "Unique violation recording email delivery for submission {SubmissionId} step {Step}, but row could not be re-read", command.SubmissionId, command.Step);
            return Result<EmailDeliveryRecord>.Failure("Failed to record email delivery.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            db.ChangeTracker.Clear();
            return Result<EmailDeliveryRecord>.NotFound($"Assessment submission '{command.SubmissionId}' not found.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to record email delivery for submission {SubmissionId} step {Step}", command.SubmissionId, command.Step);
            return Result<EmailDeliveryRecord>.Failure("Failed to record email delivery.");
        }
    }

    public async Task<Result<IReadOnlyList<EmailDeliveryRecord>>> GetEmailDeliveriesAsync(
        Guid submissionId,
        CancellationToken ct = default)
    {
        try
        {
            var rows = await db.EmailDeliveries
                .AsNoTracking()
                .Where(x => x.SubmissionId == submissionId)
                .OrderBy(x => x.Step)
                .ToListAsync(ct);

            return Result<IReadOnlyList<EmailDeliveryRecord>>.Success(
                rows.Select(ToRecord).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load email deliveries for submission {SubmissionId}", submissionId);
            return Result<IReadOnlyList<EmailDeliveryRecord>>.Failure("Failed to load email deliveries.");
        }
    }

    public async Task<Result<AssessmentSubmissionRecord>> UnsubscribeByTokenAsync(
        Guid unsubscribeToken,
        CancellationToken ct = default)
    {
        if (unsubscribeToken == Guid.Empty)
            return Result<AssessmentSubmissionRecord>.Failure("Unsubscribe token is required.", "invalid_request");

        try
        {
            var row = await db.Submissions.FirstOrDefaultAsync(x => x.UnsubscribeToken == unsubscribeToken, ct);
            if (row is null)
                return Result<AssessmentSubmissionRecord>.NotFound("Unsubscribe token not found.");

            if (row.UnsubscribedAt is null)
            {
                row.UnsubscribedAt = time.GetUtcNow();
                await db.SaveChangesAsync(ct);
            }

            return Result<AssessmentSubmissionRecord>.Success(ToRecord(row));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to process assessment unsubscribe.");
            return Result<AssessmentSubmissionRecord>.Failure("Failed to process unsubscribe.");
        }
    }

    private static AssessmentSubmissionRecord ToRecord(AssessmentSubmissionRow row) => new(
        Id: row.Id,
        CreatedAt: row.CreatedAt,
        SourceChannel: row.SourceChannel,
        CampaignOrVideoId: row.CampaignOrVideoId,
        DeviceType: row.DeviceType,
        BusinessName: row.BusinessName,
        Department: Enum.Parse<AssessmentDepartment>(row.Department, ignoreCase: true),
        AnswersJson: row.AnswersJson,
        ReadinessScore: row.ReadinessScore,
        ReadinessTier: Enum.Parse<ReadinessTier>(row.ReadinessTier, ignoreCase: true),
        EstimatedMonthlySavingsUsd: row.EstimatedMonthlySavingsUsd,
        RecommendedTrack: Enum.Parse<MonetizationTrack>(row.RecommendedTrack, ignoreCase: true),
        Email: row.Email,
        EmailCapturedAt: row.EmailCapturedAt,
        UnsubscribeToken: row.UnsubscribeToken,
        UnsubscribedAt: row.UnsubscribedAt,
        ClickedCta: row.ClickedCta,
        ClickedOfferSlug: row.ClickedOfferSlug,
        ClickedAt: row.ClickedAt);

    private static RecommendationOfferRecord ToRecord(RecommendationOfferRow row) => new(
        Id: row.Id,
        Slug: row.Slug,
        Track: Enum.Parse<MonetizationTrack>(row.Track, ignoreCase: true),
        Department: Enum.Parse<AssessmentDepartment>(row.Department, ignoreCase: true),
        ReadinessTier: Enum.Parse<ReadinessTier>(row.ReadinessTier, ignoreCase: true),
        Title: row.Title,
        Summary: row.Summary,
        CtaLabel: row.CtaLabel,
        TargetUrl: row.TargetUrl,
        SortOrder: row.SortOrder,
        IsActive: row.IsActive);

    private static PromptTemplateRecord ToRecord(PromptTemplateRow row) => new(
        Id: row.Id,
        Slug: row.Slug,
        Department: Enum.Parse<AssessmentDepartment>(row.Department, ignoreCase: true),
        ReadinessTier: Enum.Parse<ReadinessTier>(row.ReadinessTier, ignoreCase: true),
        Title: row.Title,
        PromptText: row.PromptText,
        RecommendedToolHint: row.RecommendedToolHint,
        IsOnScreen: row.IsOnScreen,
        SortOrder: row.SortOrder,
        IsActive: row.IsActive);

    private static EmailDeliveryRecord ToRecord(EmailDeliveryRow row) => new(
        Id: row.Id,
        SubmissionId: row.SubmissionId,
        Step: row.Step,
        ScheduledFor: row.ScheduledFor,
        ProviderMessageId: row.ProviderMessageId,
        Status: row.Status,
        CreatedAt: row.CreatedAt);
}
