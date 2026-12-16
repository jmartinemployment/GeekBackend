using GeekApplication.Models.Assessment;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Assessment;

public interface IAssessmentStore
{
    Task<Result<AssessmentSubmissionRecord>> CreateSubmissionAsync(
        CreateAssessmentSubmissionCommand command,
        CancellationToken ct = default);

    Task<Result<AssessmentSubmissionRecord>> GetSubmissionAsync(
        Guid id,
        CancellationToken ct = default);

    Task<Result<IReadOnlyList<RecommendationOfferRecord>>> GetOffersAsync(
        MonetizationTrack track,
        AssessmentDepartment department,
        ReadinessTier tier,
        CancellationToken ct = default);

    Task<Result<IReadOnlyList<PromptTemplateRecord>>> GetPromptsAsync(
        AssessmentDepartment department,
        ReadinessTier tier,
        bool onScreenOnly = true,
        CancellationToken ct = default);

    Task<Result<bool>> HasActiveProprietarySaasAsync(
        AssessmentDepartment department,
        CancellationToken ct = default);

    Task<Result<bool>> TrackClickAsync(
        Guid submissionId,
        string offerSlug,
        CancellationToken ct = default);

    Task<Result<AssessmentSubmissionRecord>> AttachEmailAsync(
        Guid submissionId,
        string email,
        CancellationToken ct = default);

    Task<Result<EmailDeliveryRecord>> RecordEmailDeliveryAsync(
        RecordEmailDeliveryCommand command,
        CancellationToken ct = default);

    Task<Result<IReadOnlyList<EmailDeliveryRecord>>> GetEmailDeliveriesAsync(
        Guid submissionId,
        CancellationToken ct = default);

    Task<Result<AssessmentSubmissionRecord>> UnsubscribeByTokenAsync(
        Guid unsubscribeToken,
        CancellationToken ct = default);
}
