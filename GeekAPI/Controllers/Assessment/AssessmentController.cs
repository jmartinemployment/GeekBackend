using System.Net.Mail;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.Assessment;
using GeekApplication.Interfaces.Assessment;
using GeekApplication.Models.Assessment;
using GeekApplication.Results;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Assessment;

/// <summary>
/// Caller-authenticated (X-API-Key) gateway for the AI Readiness &amp; ROI Assessment funnel.
/// Never logs visitor email addresses, email bodies, or API keys.
/// </summary>
[ApiController]
[Route("api/assessment")]
public sealed class AssessmentController(
    IAssessmentStore store,
    AssessmentEmailSequenceService emailSequence,
    IConfiguration configuration,
    ILogger<AssessmentController> logger) : ControllerBase
{
    private const string DefaultPublicSiteUrl = "https://geekatyourspot.com";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public sealed record TrackClickRequest(string? OfferSlug);
    public sealed record CaptureEmailRequest(string? Email);
    public sealed record CaptureEmailResponse(bool Saved, bool SequenceScheduled);
    public sealed record UnsubscribeRequest(Guid Token);
    public sealed record UnsubscribeResponse(bool Unsubscribed);

    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] CreateAssessmentRequest? request,
        CancellationToken ct)
    {
        if (request?.Answers is null)
            return BadRequest(new { error = "Assessment answers are required." });

        var answers = request.Answers;
        if (!Enum.IsDefined(answers.Department))
            return BadRequest(new { error = "A valid department is required." });
        if (!Enum.IsDefined(answers.ImplementationPreference))
            return BadRequest(new { error = "A valid implementationPreference is required." });
        if (string.IsNullOrWhiteSpace(answers.AiMaturity)
            || string.IsNullOrWhiteSpace(answers.WeeklyHoursLost)
            || string.IsNullOrWhiteSpace(answers.TeamSize)
            || string.IsNullOrWhiteSpace(answers.ToolStack))
        {
            return BadRequest(new { error = "All required assessment answers must be provided." });
        }

        var proprietaryResult = await store.HasActiveProprietarySaasAsync(answers.Department, ct).ConfigureAwait(false);
        if (!proprietaryResult.IsSuccess)
            return MapFailure(proprietaryResult);

        AssessmentEvaluation evaluation;
        try
        {
            evaluation = AssessmentScorer.Evaluate(answers, proprietaryResult.Value);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        var normalizedSource = AssessmentScorer.NormalizeSourceChannel(request.SourceChannel);
        var deviceType = string.IsNullOrWhiteSpace(request.DeviceType) ? "unknown" : request.DeviceType.Trim();
        var businessName = string.IsNullOrWhiteSpace(answers.BusinessName) ? null : answers.BusinessName.Trim();
        var campaignOrVideoId = string.IsNullOrWhiteSpace(request.CampaignOrVideoId) ? null : request.CampaignOrVideoId.Trim();

        var command = new CreateAssessmentSubmissionCommand(
            SourceChannel: normalizedSource,
            CampaignOrVideoId: campaignOrVideoId,
            DeviceType: deviceType,
            BusinessName: businessName,
            Department: answers.Department,
            AnswersJson: JsonSerializer.Serialize(answers, JsonOpts),
            ReadinessScore: evaluation.Score,
            ReadinessTier: evaluation.Tier,
            EstimatedMonthlySavingsUsd: evaluation.EstimatedMonthlySavingsUsd,
            RecommendedTrack: evaluation.RecommendedTrack);

        var createdResult = await store.CreateSubmissionAsync(command, ct).ConfigureAwait(false);
        if (!createdResult.IsSuccess)
            return MapFailure(createdResult);

        var submission = createdResult.Value!;
        var enriched = await BuildResultResponseAsync(submission, ct).ConfigureAwait(false);
        if (!enriched.IsSuccess)
            return MapFailure(enriched);

        logger.LogInformation(
            "Created assessment submission {SubmissionId} for department {Department} (tier={Tier}, track={Track}, source={Source}).",
            submission.Id,
            submission.Department,
            submission.ReadinessTier,
            submission.RecommendedTrack,
            submission.SourceChannel);

        return CreatedAtAction(nameof(GetById), new { id = submission.Id }, enriched.Value);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return NotFound(new { error = "Assessment submission not found." });

        var submissionResult = await store.GetSubmissionAsync(id, ct).ConfigureAwait(false);
        if (!submissionResult.IsSuccess)
            return MapFailure(submissionResult);

        var enriched = await BuildResultResponseAsync(submissionResult.Value!, ct).ConfigureAwait(false);
        return enriched.IsSuccess ? Ok(enriched.Value) : MapFailure(enriched);
    }

    [HttpPost("{id:guid}/track-click")]
    public async Task<IActionResult> TrackClick(
        Guid id,
        [FromBody] TrackClickRequest? request,
        CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.OfferSlug))
            return BadRequest(new { error = "offerSlug is required." });

        var result = await store.TrackClickAsync(id, request.OfferSlug.Trim(), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            return MapFailure(result);

        return NoContent();
    }

    [HttpPatch("{id:guid}/email")]
    public async Task<IActionResult> CaptureEmail(
        Guid id,
        [FromBody] CaptureEmailRequest? request,
        CancellationToken ct)
    {
        if (!IsValidEmail(request?.Email, out var trimmedEmail))
            return BadRequest(new { error = "A valid email address is required." });

        var publicBaseUrl = configuration["PUBLIC_SITE_URL"]
            ?? Environment.GetEnvironmentVariable("PUBLIC_SITE_URL")
            ?? DefaultPublicSiteUrl;

        var result = await emailSequence.EnqueueSequenceAsync(id, trimmedEmail, publicBaseUrl, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            return MapFailure(result);

        var sequenceResult = result.Value!;
        var sequenceScheduled = sequenceResult.Deliveries.Any(d =>
            string.Equals(d.Status, "sent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(d.Status, "scheduled", StringComparison.OrdinalIgnoreCase));

        if (sequenceResult.Submission.UnsubscribedAt is null && !sequenceScheduled)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { error = "We saved your email, but could not send your roadmap right now. Please try again shortly." });
        }

        return Ok(new CaptureEmailResponse(Saved: true, SequenceScheduled: sequenceScheduled));
    }

    [HttpPost("unsubscribe")]
    public async Task<IActionResult> Unsubscribe(
        [FromBody] UnsubscribeRequest? request,
        CancellationToken ct)
    {
        if (request is null || request.Token == Guid.Empty)
            return BadRequest(new { error = "A valid unsubscribe token is required." });

        var result = await emailSequence.UnsubscribeAsync(request.Token, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            return MapFailure(result);

        return Ok(new UnsubscribeResponse(Unsubscribed: true));
    }

    private async Task<Result<AssessmentResultResponse>> BuildResultResponseAsync(
        AssessmentSubmissionRecord submission,
        CancellationToken ct)
    {
        var promptsResult = await store.GetPromptsAsync(
            submission.Department,
            submission.ReadinessTier,
            onScreenOnly: true,
            ct).ConfigureAwait(false);
        if (!promptsResult.IsSuccess)
            return PropagateFailure<IReadOnlyList<PromptTemplateRecord>, AssessmentResultResponse>(promptsResult);

        var offersResult = await store.GetOffersAsync(
            submission.RecommendedTrack,
            submission.Department,
            submission.ReadinessTier,
            ct).ConfigureAwait(false);
        if (!offersResult.IsSuccess)
            return PropagateFailure<IReadOnlyList<RecommendationOfferRecord>, AssessmentResultResponse>(offersResult);

        return Result<AssessmentResultResponse>.Success(new AssessmentResultResponse(
            Id: submission.Id,
            CreatedAt: submission.CreatedAt,
            SourceChannel: submission.SourceChannel,
            CampaignOrVideoId: submission.CampaignOrVideoId,
            DeviceType: submission.DeviceType,
            BusinessName: submission.BusinessName,
            Department: submission.Department,
            ReadinessScore: submission.ReadinessScore,
            ReadinessTier: submission.ReadinessTier,
            EstimatedMonthlySavingsUsd: submission.EstimatedMonthlySavingsUsd,
            RecommendedTrack: submission.RecommendedTrack,
            EmailCaptured: !string.IsNullOrWhiteSpace(submission.Email) || submission.EmailCapturedAt is not null,
            Prompts: promptsResult.Value!,
            Offers: offersResult.Value!));
    }

    private IActionResult MapFailure<T>(Result<T> result)
    {
        var message = string.IsNullOrWhiteSpace(result.Error) ? "Assessment operation failed." : result.Error;
        if (result.Status == ResultStatus.NotFound)
            return NotFound(new { error = message });
        if (string.Equals(result.ErrorCode, "invalid_request", StringComparison.Ordinal))
            return BadRequest(new { error = message });
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = message });
    }

    private static Result<TOut> PropagateFailure<TIn, TOut>(Result<TIn> source)
    {
        var error = source.Error ?? "Assessment operation failed.";
        if (source.Status == ResultStatus.NotFound)
            return Result<TOut>.NotFound(error);
        return source.ErrorCode is not null
            ? Result<TOut>.Failure(error, source.ErrorCode)
            : Result<TOut>.Failure(error);
    }

    private static bool IsValidEmail(string? raw, out string trimmed)
    {
        trimmed = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var candidate = raw.Trim();
        if (candidate.Length > 254 || candidate.Any(char.IsWhiteSpace))
            return false;

        var atIndex = candidate.IndexOf('@');
        if (atIndex <= 0 || atIndex != candidate.LastIndexOf('@') || atIndex == candidate.Length - 1)
            return false;

        var domain = candidate[(atIndex + 1)..];
        var dotIndex = domain.LastIndexOf('.');
        if (dotIndex <= 0 || dotIndex == domain.Length - 1 || domain.Contains("..", StringComparison.Ordinal))
            return false;

        try
        {
            var parsed = new MailAddress(candidate);
            if (!string.Equals(parsed.Address, candidate, StringComparison.Ordinal))
                return false;
        }
        catch (FormatException)
        {
            return false;
        }

        trimmed = candidate;
        return true;
    }
}
