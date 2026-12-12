using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>repo/catering search and notifications (Sprint 2.1) over the GeekRepository client. The active business rides on its header.</summary>
public sealed class HttpCateringFrameStore(HttpClient http, ILogger<HttpCateringFrameStore> logger) : ICateringFrameStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public Task<Result<CateringSearchResults>> SearchAsync(string query, CancellationToken ct = default) =>
        Send<CateringSearchResults>(HttpMethod.Get, $"repo/catering/search?q={Uri.EscapeDataString(query ?? "")}", null, ct);

    public Task<Result<CateringNotification>> AddNotificationAsync(AddCateringNotificationCommand command, CancellationToken ct = default) =>
        Send<CateringNotification>(HttpMethod.Post, "repo/catering/notifications", command, ct);

    public Task<Result<CateringNotificationFeed>> NotificationsAsync(string person, int limit, CancellationToken ct = default) =>
        Send<CateringNotificationFeed>(HttpMethod.Get, $"repo/catering/notifications?person={Uri.EscapeDataString(person ?? "")}&limit={limit}", null, ct);

    public Task<Result<CateringNotificationFeed>> MarkReadAsync(MarkCateringNotificationsReadCommand command, CancellationToken ct = default) =>
        Send<CateringNotificationFeed>(HttpMethod.Post, "repo/catering/notifications/read", command, ct);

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
