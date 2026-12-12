using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>repo/catering/businesses over the GeekRepository client. These routes need no active business.</summary>
public sealed class HttpCateringBusinessStore(HttpClient http, ILogger<HttpCateringBusinessStore> logger) : ICateringBusinessStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    public Task<Result<ProvisionedCateringBusiness>> ProvisionAsync(ProvisionCateringBusinessCommand command, CancellationToken ct = default) =>
        Send<ProvisionedCateringBusiness>(HttpMethod.Post, "repo/catering/businesses", command, ct);

    public Task<Result<CateringBusiness>> GetAsync(Guid id, CancellationToken ct = default) =>
        Send<CateringBusiness>(HttpMethod.Get, $"repo/catering/businesses/{id}", null, ct);

    public Task<Result<CateringBusiness>> FindByHostAsync(string host, CancellationToken ct = default) =>
        Send<CateringBusiness>(HttpMethod.Get, $"repo/catering/businesses/by-host/{Uri.EscapeDataString(host)}", null, ct);

    public async Task<Result<IReadOnlyList<CateringBusiness>>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var result = await Send<List<CateringBusiness>>(HttpMethod.Post, "repo/catering/businesses/lookup", ids, ct);
        return result.IsSuccess
            ? Result<IReadOnlyList<CateringBusiness>>.Success(result.Value!)
            : Result<IReadOnlyList<CateringBusiness>>.Failure(result.Error ?? "The lookup failed.", result.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    public Task<Result<CateringBusiness>> UpdateSettingsAsync(Guid id, UpdateCateringBusinessCommand command, CancellationToken ct = default) =>
        Send<CateringBusiness>(HttpMethod.Put, $"repo/catering/businesses/{id}/settings", command, ct);

    public Task<Result<CateringBusiness>> SetPaymentsLinkAsync(Guid id, CateringPaymentsLink? link, CancellationToken ct = default) =>
        link is null
            ? Send<CateringBusiness>(HttpMethod.Delete, $"repo/catering/businesses/{id}/payments-link", null, ct)
            : Send<CateringBusiness>(HttpMethod.Put, $"repo/catering/businesses/{id}/payments-link", link, ct);

    public Task<Result<CateringBusiness>> SetAccountingLinkAsync(Guid id, CateringAccountingLink? link, CancellationToken ct = default) =>
        link is null
            ? Send<CateringBusiness>(HttpMethod.Delete, $"repo/catering/businesses/{id}/accounting-link", null, ct)
            : Send<CateringBusiness>(HttpMethod.Put, $"repo/catering/businesses/{id}/accounting-link", link, ct);

    public Task<Result<CateringBusiness>> SetAccountingTaxAsync(Guid id, string? taxId, CancellationToken ct = default) =>
        Send<CateringBusiness>(HttpMethod.Put, $"repo/catering/businesses/{id}/accounting-tax", new { taxId }, ct);

    public Task<Result<CateringBusiness>> SetAccountingSubscriptionAsync(Guid id, string subscriptionId, string sealedSecret, CancellationToken ct = default) =>
        Send<CateringBusiness>(HttpMethod.Put, $"repo/catering/businesses/{id}/accounting-subscription", new { subscriptionId, sealedSecret }, ct);

    public Task<Result<Guid>> DeleteUnusedAsync(Guid id, CancellationToken ct = default) =>
        Send<Guid>(HttpMethod.Delete, $"repo/catering/businesses/{id}", null, ct);

    private async Task<Result<T>> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var value = string.IsNullOrWhiteSpace(text) ? default : JsonSerializer.Deserialize<T>(text, JsonOpts);
                return value is null
                    ? Result<T>.Failure("GeekRepository answered a body that did not parse.", CateringFailureCodes.StoreUnavailable)
                    : Result<T>.Success(value);
            }
            var code = response.StatusCode switch
            {
                HttpStatusCode.NotFound => CateringFailureCodes.NotFound,
                HttpStatusCode.BadRequest => CateringFailureCodes.InvalidRequest,
                HttpStatusCode.Conflict => CateringFailureCodes.Conflict,
                _ => CateringFailureCodes.StoreUnavailable,
            };
            if (code == CateringFailureCodes.StoreUnavailable)
                logger.LogError("GeekRepository answered {Status} for {Method} {Path}.", (int)response.StatusCode, method.Method, path);
            var message = string.IsNullOrWhiteSpace(text) ? "GeekRepository refused the request." : text.Trim();
            return Result<T>.Failure(message.Length > 300 ? message[..300] : message, code);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "GeekRepository unreachable for {Method} {Path}.", method.Method, path);
            return Result<T>.Failure("GeekRepository unreachable.", CateringFailureCodes.StoreUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogError("GeekRepository timed out for {Method} {Path}.", method.Method, path);
            return Result<T>.Failure("GeekRepository timed out.", CateringFailureCodes.StoreUnavailable);
        }
    }
}
