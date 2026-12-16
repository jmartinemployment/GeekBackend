using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

public sealed class HttpCateringOperationsStore(HttpClient http, ILogger<HttpCateringOperationsStore> logger) : ICateringOperationsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public Task<Result<IReadOnlyList<CateringHaccpLog>>> ListHaccpLogsAsync(Guid jobId, CancellationToken ct = default) =>
        SendList<CateringHaccpLog>(HttpMethod.Get, $"repo/catering/jobs/{jobId}/haccp", null, ct);

    public Task<Result<CateringHaccpLog>> RecordHaccpLogAsync(Guid jobId, RecordHaccpLogCommand command, CancellationToken ct = default) =>
        Send<CateringHaccpLog>(HttpMethod.Post, $"repo/catering/jobs/{jobId}/haccp", command, ct);

    public Task<Result<CateringReminderRules>> GetReminderRulesAsync(CancellationToken ct = default) =>
        Send<CateringReminderRules>(HttpMethod.Get, "repo/catering/settings/reminders", null, ct);

    public Task<Result<CateringReminderRules>> SaveReminderRulesAsync(SaveCateringReminderRulesCommand command, CancellationToken ct = default) =>
        Send<CateringReminderRules>(HttpMethod.Put, "repo/catering/settings/reminders", command, ct);

    private async Task<Result<IReadOnlyList<T>>> SendList<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var result = await Send<List<T>>(method, path, body, ct);
        return result.IsSuccess
            ? Result<IReadOnlyList<T>>.Success(result.Value!)
            : Result<IReadOnlyList<T>>.Failure(result.Error ?? "The catering operations store failed.", result.ErrorCode);
    }

    private async Task<Result<T>> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(method, path);
            if (body is not null)
                req.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
            using var res = await http.SendAsync(req, ct);
            var raw = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode)
            {
                var value = JsonSerializer.Deserialize<T>(raw, JsonOpts);
                return value is not null
                    ? Result<T>.Success(value)
                    : Result<T>.Failure("The catering operations store returned an empty body.", CateringFailureCodes.StoreUnavailable);
            }
            var detail = string.IsNullOrWhiteSpace(raw) ? res.ReasonPhrase ?? "Request failed." : raw.Trim('"');
            return res.StatusCode switch
            {
                HttpStatusCode.NotFound => Result<T>.Failure(detail, CateringFailureCodes.NotFound),
                HttpStatusCode.BadRequest => Result<T>.Failure(detail, CateringFailureCodes.InvalidRequest),
                HttpStatusCode.Conflict => Result<T>.Failure(detail, CateringFailureCodes.Conflict),
                _ => Result<T>.Failure(detail, CateringFailureCodes.StoreUnavailable),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "HttpCateringOperationsStore failed {Method} {Path}", method, path);
            return Result<T>.Failure("The catering operations store could not be reached.", CateringFailureCodes.StoreUnavailable);
        }
    }
}
