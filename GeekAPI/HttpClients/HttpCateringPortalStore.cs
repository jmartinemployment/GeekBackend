using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

public sealed class HttpCateringPortalStore(HttpClient http, ILogger<HttpCateringPortalStore> logger) : ICateringPortalStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public Task<Result<CateringPortalSettings>> GetSettingsAsync(CancellationToken ct = default) =>
        Send<CateringPortalSettings>(HttpMethod.Get, "repo/catering/portal/settings", null, ct);

    public Task<Result<CateringPortalSettings>> SaveSettingsAsync(SaveCateringPortalSettingsCommand command, CancellationToken ct = default) =>
        Send<CateringPortalSettings>(HttpMethod.Put, "repo/catering/portal/settings", command, ct);

    public Task<Result<IReadOnlyList<CateringPortalPage>>> ListPagesAsync(CancellationToken ct = default) =>
        SendList<CateringPortalPage>(HttpMethod.Get, "repo/catering/portal/pages", null, ct);

    public Task<Result<CateringPortalPage>> SavePageAsync(Guid? id, uint? expectedVersion, SaveCateringPortalPageCommand command, CancellationToken ct = default)
    {
        if (id is null || id == Guid.Empty)
            return Send<CateringPortalPage>(HttpMethod.Post, "repo/catering/portal/pages", command, ct);
        var path = expectedVersion is { } v
            ? $"repo/catering/portal/pages/{id}?version={v}"
            : $"repo/catering/portal/pages/{id}";
        return Send<CateringPortalPage>(HttpMethod.Put, path, command, ct);
    }

    public Task<Result<bool>> DeletePageAsync(Guid id, CancellationToken ct = default) =>
        Send<bool>(HttpMethod.Delete, $"repo/catering/portal/pages/{id}", null, ct);

    public Task<Result<bool>> SeedDefaultsAsync(Guid businessId, string businessName, CancellationToken ct = default) =>
        Send<bool>(HttpMethod.Post, $"repo/catering/portal/seed/{businessId}", new { businessName }, ct);

    public Task<Result<IReadOnlyList<CateringClientOrderSummary>>> ListClientOrdersAsync(string customerId, CancellationToken ct = default) =>
        SendList<CateringClientOrderSummary>(HttpMethod.Get, $"repo/catering/portal/client-orders?customerId={Uri.EscapeDataString(customerId)}", null, ct);

    private async Task<Result<IReadOnlyList<T>>> SendList<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var result = await Send<List<T>>(method, path, body, ct);
        return result.IsSuccess
            ? Result<IReadOnlyList<T>>.Success(result.Value!)
            : Result<IReadOnlyList<T>>.Failure(result.Error ?? "The portal store failed.", result.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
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
                    : Result<T>.Failure("The portal store returned an empty body.", CateringFailureCodes.StoreUnavailable);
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
            logger.LogWarning(ex, "HttpCateringPortalStore failed {Method} {Path}", method, path);
            return Result<T>.Failure("The portal store could not be reached.", CateringFailureCodes.StoreUnavailable);
        }
    }
}
