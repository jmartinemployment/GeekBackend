using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>repo/catering/email over the GeekRepository client (Track P4). The active business rides on the business header.</summary>
public sealed class HttpCateringEmailStore(HttpClient http, ILogger<HttpCateringEmailStore> logger) : ICateringEmailStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public Task<Result<bool>> IsSuppressedAsync(string address, CancellationToken ct = default) =>
        Send<bool>(HttpMethod.Get, $"repo/catering/email/suppressed?address={Uri.EscapeDataString(address)}", null, ct);

    public Task<Result<CateringEmailRecord>> RecordAsync(RecordCateringEmailCommand command, CancellationToken ct = default) =>
        Send<CateringEmailRecord>(HttpMethod.Post, "repo/catering/email/messages", command, ct);

    public Task<Result<bool>> ApplyProviderEventAsync(string providerId, string status, string? detail, string? address, CancellationToken ct = default) =>
        Send<bool>(HttpMethod.Post, "repo/catering/email/provider-events", new { providerId, status, detail, address }, ct);

    public async Task<Result<IReadOnlyList<CateringEmailRecord>>> ForJobAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var result = await Send<List<CateringEmailRecord>>(HttpMethod.Get, $"repo/catering/email/jobs/{fulfillmentId}", null, ct);
        return result.IsSuccess ? Result<IReadOnlyList<CateringEmailRecord>>.Success(result.Value!) : Result<IReadOnlyList<CateringEmailRecord>>.Failure(result.Error!, result.ErrorCode!);
    }

    private async Task<Result<T>> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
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
            var parsed = JsonSerializer.Deserialize<T>(text, JsonOpts);
            return parsed is null
                ? Result<T>.Failure("GeekRepository answered a body that did not parse.", CateringFailureCodes.StoreUnavailable)
                : Result<T>.Success(parsed);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "GeekRepository unreachable for {Method} {Path}.", method.Method, path);
            return Result<T>.Failure("GeekRepository unreachable.", CateringFailureCodes.StoreUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<T>.Failure("GeekRepository timed out.", CateringFailureCodes.StoreUnavailable);
        }
        catch (JsonException)
        {
            return Result<T>.Failure("GeekRepository answered a body that did not parse.", CateringFailureCodes.StoreUnavailable);
        }
    }
}
