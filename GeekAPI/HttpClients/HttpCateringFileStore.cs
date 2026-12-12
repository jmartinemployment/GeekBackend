using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>repo/catering/files over the GeekRepository client, which names the active business on every call.</summary>
public sealed class HttpCateringFileStore(HttpClient http, ILogger<HttpCateringFileStore> logger) : ICateringFileStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    public Task<Result<Guid>> RecordAsync(RecordCateringFileCommand command, CancellationToken ct = default) =>
        Send<Guid>(HttpMethod.Post, "repo/catering/files", command, ct);

    public Task<Result<CateringFileRetention>> GetRetentionAsync(CancellationToken ct = default) =>
        Send<CateringFileRetention>(HttpMethod.Get, "repo/catering/files/retention", null, ct);

    public Task<Result<CateringFileRetention>> SetRetentionAsync(CateringFileRetention retention, CancellationToken ct = default) =>
        Send<CateringFileRetention>(HttpMethod.Put, "repo/catering/files/retention", retention, ct);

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
