using System.Text.Json.Serialization;

namespace GeekApplication.Models.Assessment;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AssessmentDepartment
{
    CustomerService,
    Marketing,
    Accounting,
    Operations
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReadinessTier
{
    Beginner,
    Intermediate,
    Advanced
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MonetizationTrack
{
    AffiliateTools,
    ProprietarySaaS,
    ConsultingAudit
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ImplementationPreference
{
    DiyLowBudget,
    TurnkeySaaS,
    DoneForYou
}

public sealed record AssessmentAnswers(
    AssessmentDepartment Department,
    string AiMaturity,
    string WeeklyHoursLost,
    string TeamSize,
    string ToolStack,
    ImplementationPreference ImplementationPreference,
    string? BusinessName = null,
    string? PrimaryGoalNote = null);

public sealed record AssessmentEvaluation(
    int Score,
    ReadinessTier Tier,
    int EstimatedMonthlySavingsUsd,
    MonetizationTrack RecommendedTrack);

public sealed record CreateAssessmentRequest(
    AssessmentAnswers Answers,
    string? SourceChannel = null,
    string? CampaignOrVideoId = null,
    string? DeviceType = null);

public sealed record CreateAssessmentSubmissionCommand(
    string SourceChannel,
    string? CampaignOrVideoId,
    string DeviceType,
    string? BusinessName,
    AssessmentDepartment Department,
    string AnswersJson,
    int ReadinessScore,
    ReadinessTier ReadinessTier,
    int EstimatedMonthlySavingsUsd,
    MonetizationTrack RecommendedTrack);

public sealed record AssessmentSubmissionRecord(
    Guid Id,
    DateTimeOffset CreatedAt,
    string SourceChannel,
    string? CampaignOrVideoId,
    string DeviceType,
    string? BusinessName,
    AssessmentDepartment Department,
    string AnswersJson,
    int ReadinessScore,
    ReadinessTier ReadinessTier,
    int EstimatedMonthlySavingsUsd,
    MonetizationTrack RecommendedTrack,
    string? Email,
    DateTimeOffset? EmailCapturedAt,
    Guid UnsubscribeToken,
    DateTimeOffset? UnsubscribedAt,
    bool ClickedCta,
    string? ClickedOfferSlug,
    DateTimeOffset? ClickedAt);

public sealed record RecommendationOfferRecord(
    Guid Id,
    string Slug,
    MonetizationTrack Track,
    AssessmentDepartment Department,
    ReadinessTier ReadinessTier,
    string Title,
    string Summary,
    string CtaLabel,
    string TargetUrl,
    int SortOrder,
    bool IsActive);

public sealed record PromptTemplateRecord(
    Guid Id,
    string Slug,
    AssessmentDepartment Department,
    ReadinessTier ReadinessTier,
    string Title,
    string PromptText,
    string RecommendedToolHint,
    bool IsOnScreen,
    int SortOrder,
    bool IsActive);

public sealed record EmailDeliveryRecord(
    Guid Id,
    Guid SubmissionId,
    int Step,
    DateTimeOffset ScheduledFor,
    string? ProviderMessageId,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record RecordEmailDeliveryCommand(
    Guid SubmissionId,
    int Step,
    DateTimeOffset ScheduledFor,
    string? ProviderMessageId,
    string Status);

public sealed record AssessmentResultResponse(
    Guid Id,
    DateTimeOffset CreatedAt,
    string SourceChannel,
    string? CampaignOrVideoId,
    string DeviceType,
    string? BusinessName,
    AssessmentDepartment Department,
    int ReadinessScore,
    ReadinessTier ReadinessTier,
    int EstimatedMonthlySavingsUsd,
    MonetizationTrack RecommendedTrack,
    bool EmailCaptured,
    IReadOnlyList<PromptTemplateRecord> Prompts,
    IReadOnlyList<RecommendationOfferRecord> Offers);
