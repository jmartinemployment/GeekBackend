using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekApplication.Interfaces.Assessment;
using GeekApplication.Models.Assessment;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// HTTP proxy to GeekRepository's internal repo/assessment/* endpoints using the signed GeekRepository HttpClient.
/// Never logs request/response bodies or visitor email addresses.
/// </summary>
public sealed class HttpAssessmentStore(HttpClient http, ILogger<HttpAssessmentStore> logger) : IAssessmentStore
{
    private const string InvalidRequestCode = "invalid_request";
    private const string StoreUnavailableCode = "store_unavailable";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public Task<Result<AssessmentSubmissionRecord>> CreateSubmissionAsync(
        CreateAssessmentSubmissionCommand command,
        CancellationToken ct = default) =>
        SendAsync<AssessmentSubmissionRecord>(HttpMethod.Post, "repo/assessment/submissions", command, ct);

    public Task<Result<AssessmentSubmissionRecord>> GetSubmissionAsync(
        Guid id,
        CancellationToken ct = default) =>
        SendAsync<AssessmentSubmissionRecord>(HttpMethod.Get, $"repo/assessment/submissions/{id}", null, ct);

    public async Task<Result<IReadOnlyList<RecommendationOfferRecord>>> GetOffersAsync(
        MonetizationTrack track,
        AssessmentDepartment department,
        ReadinessTier tier,
        CancellationToken ct = default)
    {
        var path = $"repo/assessment/offers?track={Uri.EscapeDataString(track.ToString())}&department={Uri.EscapeDataString(department.ToString())}&tier={Uri.EscapeDataString(tier.ToString())}";
        return ToReadOnlyList(await SendAsync<List<RecommendationOfferRecord>>(HttpMethod.Get, path, null, ct).ConfigureAwait(false));
    }

    public async Task<Result<IReadOnlyList<PromptTemplateRecord>>> GetPromptsAsync(
        AssessmentDepartment department,
        ReadinessTier tier,
        bool onScreenOnly = true,
        CancellationToken ct = default)
    {
        var flag = onScreenOnly ? "true" : "false";
        var path = $"repo/assessment/prompts?department={Uri.EscapeDataString(department.ToString())}&tier={Uri.EscapeDataString(tier.ToString())}&onScreenOnly={flag}";
        return ToReadOnlyList(await SendAsync<List<PromptTemplateRecord>>(HttpMethod.Get, path, null, ct).ConfigureAwait(false));
    }

    public Task<Result<bool>> HasActiveProprietarySaasAsync(
        AssessmentDepartment department,
        CancellationToken ct = default) =>
        SendAsync<bool>(
            HttpMethod.Get,
            $"repo/assessment/offers/has-proprietary-saas?department={Uri.EscapeDataString(department.ToString())}",
            null,
            ct);

    public Task<Result<bool>> TrackClickAsync(
        Guid submissionId,
        string offerSlug,
        CancellationToken ct = default) =>
        SendAsync<bool>(
            HttpMethod.Post,
            $"repo/assessment/submissions/{submissionId}/track-click",
            new { offerSlug },
            ct);

    public Task<Result<AssessmentSubmissionRecord>> AttachEmailAsync(
        Guid submissionId,
        string email,
        CancellationToken ct = default) =>
        SendAsync<AssessmentSubmissionRecord>(
            HttpMethod.Patch,
            $"repo/assessment/submissions/{submissionId}/email",
            new { email },
            ct);

    public Task<Result<EmailDeliveryRecord>> RecordEmailDeliveryAsync(
        RecordEmailDeliveryCommand command,
        CancellationToken ct = default) =>
        SendAsync<EmailDeliveryRecord>(
            HttpMethod.Post,
            $"repo/assessment/submissions/{command.SubmissionId}/email-deliveries",
            command,
            ct);

    public async Task<Result<IReadOnlyList<EmailDeliveryRecord>>> GetEmailDeliveriesAsync(
        Guid submissionId,
        CancellationToken ct = default) =>
        ToReadOnlyList(await SendAsync<List<EmailDeliveryRecord>>(
            HttpMethod.Get,
            $"repo/assessment/submissions/{submissionId}/email-deliveries",
            null,
            ct).ConfigureAwait(false));

    public Task<Result<AssessmentSubmissionRecord>> UnsubscribeByTokenAsync(
        Guid unsubscribeToken,
        CancellationToken ct = default) =>
        SendAsync<AssessmentSubmissionRecord>(
            HttpMethod.Post,
            "repo/assessment/unsubscribe",
            new { unsubscribeToken },
            ct);

    private static Result<IReadOnlyList<T>> ToReadOnlyList<T>(Result<List<T>> result)
    {
        if (result.IsSuccess)
            return Result<IReadOnlyList<T>>.Success(result.Value!);
        if (result.Status == ResultStatus.NotFound)
            return Result<IReadOnlyList<T>>.NotFound(result.Error ?? "Not found.");
        return result.ErrorCode is not null
            ? Result<IReadOnlyList<T>>.Failure(result.Error ?? "Assessment store failed.", result.ErrorCode)
            : Result<IReadOnlyList<T>>.Failure(result.Error ?? "Assessment store failed.");
    }

    private async Task<Result<T>> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                request.Content = new StringContent(
                    JsonSerializer.Serialize(body, JsonOpts),
                    Encoding.UTF8,
                    "application/json");
            }

            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var message = string.IsNullOrWhiteSpace(text) ? "GeekRepository refused the assessment request." : text.Trim();
                if (message.Length > 300)
                    message = message[..300];

                if (response.StatusCode == HttpStatusCode.NotFound)
                    return Result<T>.NotFound(message);

                if (response.StatusCode == HttpStatusCode.BadRequest)
                    return Result<T>.Failure(message, InvalidRequestCode);

                logger.LogError(
                    "GeekRepository answered {Status} for {Method} {Path}.",
                    (int)response.StatusCode,
                    method.Method,
                    path);
                return Result<T>.Failure(message, StoreUnavailableCode);
            }

            var parsed = JsonSerializer.Deserialize<T>(text, JsonOpts);
            return parsed is null
                ? Result<T>.Failure("GeekRepository answered an unreadable assessment payload.", StoreUnavailableCode)
                : Result<T>.Success(parsed);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "GeekRepository unreachable for {Method} {Path}.", method.Method, path);
            return Result<T>.Failure("GeekRepository unreachable.", StoreUnavailableCode);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<T>.Failure("GeekRepository timed out.", StoreUnavailableCode);
        }
        catch (JsonException)
        {
            return Result<T>.Failure("GeekRepository answered an unreadable assessment payload.", StoreUnavailableCode);
        }
    }
}
