using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// repo/catering/* over the GeekRepository client. 404 is not_found, 400 is invalid_request,
/// 409 is conflict and carries the current item, and anything else is store_unavailable.
/// </summary>
public sealed class HttpCateringMenuStore(HttpClient http, ILogger<HttpCateringMenuStore> logger) : ICateringMenuStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public async Task<Result<IReadOnlyList<CateringLocation>>> ListLocationsAsync(CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<CateringLocation>>(HttpMethod.Get, "repo/catering/locations", null, null, ct));

    public async Task<Result<IReadOnlyList<CateringItem>>> ListItemsAsync(Guid locationId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<CateringItem>>(HttpMethod.Get, $"repo/catering/items?locationId={locationId}", null, null, ct));

    public Task<Result<CateringItem>> GetItemAsync(Guid id, CancellationToken ct = default) =>
        SendAsync<CateringItem>(HttpMethod.Get, $"repo/catering/items/{id}", null, null, ct);

    public Task<Result<CateringItem>> CreateItemAsync(CreateCateringItemCommand command, CancellationToken ct = default) =>
        SendAsync<CateringItem>(HttpMethod.Post, "repo/catering/items", command, null, ct);

    public async Task<CateringWrite> UpdateItemAsync(Guid id, uint version, UpdateCateringItemCommand command, CancellationToken ct = default)
    {
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, $"repo/catering/items/{id}");
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{version.ToString(CultureInfo.InvariantCulture)}\"");
            request.Content = new StringContent(JsonSerializer.Serialize(command, JsonOpts), Encoding.UTF8, "application/json");
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "GeekRepository unreachable for PUT repo/catering/items/{Id}.", id);
            return CateringWrite.Fail("GeekRepository unreachable.", CateringFailureCodes.StoreUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogError("GeekRepository timed out for PUT repo/catering/items/{Id}.", id);
            return CateringWrite.Fail("GeekRepository timed out.", CateringFailureCodes.StoreUnavailable);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                var stale = await Read<CateringItem>(response, ct);
                return stale is null
                    ? CateringWrite.Fail("The menu item changed. Reload it and try again.", CateringFailureCodes.Conflict)
                    : CateringWrite.Stale(stale);
            }

            if (!response.IsSuccessStatusCode)
            {
                var message = await ReadMessage(response, ct);
                var code = response.StatusCode switch
                {
                    HttpStatusCode.NotFound => CateringFailureCodes.NotFound,
                    HttpStatusCode.BadRequest => CateringFailureCodes.InvalidRequest,
                    _ => CateringFailureCodes.StoreUnavailable,
                };
                if (code == CateringFailureCodes.StoreUnavailable)
                    logger.LogError("GeekRepository answered {Status} for PUT repo/catering/items/{Id}.", (int)response.StatusCode, id);
                return CateringWrite.Fail(message ?? "The menu update failed.", code);
            }

            var saved = await Read<CateringItem>(response, ct);
            return saved is null
                ? CateringWrite.Fail("GeekRepository answered an empty body.", CateringFailureCodes.StoreUnavailable)
                : CateringWrite.Ok(saved);
        }
    }

    public Task<CateringLocationWrite> UpdateLocationAsync(Guid id, uint version, UpdateCateringLocationCommand command, CancellationToken ct = default) =>
        PutLocationAsync($"repo/catering/locations/{id}", id, version, command, ct);

    public Task<CateringLocationWrite> UpdateDepositRulesAsync(Guid id, uint version, UpdateCateringDepositRulesCommand command, CancellationToken ct = default) =>
        PutLocationAsync($"repo/catering/locations/{id}/deposit-rules", id, version, command, ct);

    public Task<CateringLocationWrite> UpdateOrderingAsync(Guid id, uint version, UpdateCateringOrderingCommand command, CancellationToken ct = default) =>
        PutLocationAsync($"repo/catering/locations/{id}/ordering", id, version, command, ct);

    public Task<CateringLocationWrite> UpdateLocationClocksAsync(Guid id, uint version, UpdateCateringLocationClocksCommand command, CancellationToken ct = default) =>
        PutLocationAsync($"repo/catering/locations/{id}/clocks", id, version, command, ct);

    public Task<Result<CateringDeliveryZone>> UpdateZoneAsync(Guid id, UpdateCateringDeliveryZoneCommand command, CancellationToken ct = default) =>
        SendAsync<CateringDeliveryZone>(HttpMethod.Put, $"repo/catering/zones/{id}", command, null, ct);

    private async Task<CateringLocationWrite> PutLocationAsync(string path, Guid id, uint version, object command, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, path);
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{version.ToString(CultureInfo.InvariantCulture)}\"");
            request.Content = new StringContent(JsonSerializer.Serialize(command, JsonOpts), Encoding.UTF8, "application/json");
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "GeekRepository unreachable for PUT repo/catering/locations/{Id}.", id);
            return CateringLocationWrite.Fail("GeekRepository unreachable.", CateringFailureCodes.StoreUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogError("GeekRepository timed out for PUT repo/catering/locations/{Id}.", id);
            return CateringLocationWrite.Fail("GeekRepository timed out.", CateringFailureCodes.StoreUnavailable);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                var stale = await Read<CateringLocation>(response, ct);
                return stale is null
                    ? CateringLocationWrite.Fail("The location changed. Reload it and try again.", CateringFailureCodes.Conflict)
                    : CateringLocationWrite.Stale(stale);
            }

            if (!response.IsSuccessStatusCode)
            {
                var message = await ReadMessage(response, ct);
                var code = response.StatusCode switch
                {
                    HttpStatusCode.NotFound => CateringFailureCodes.NotFound,
                    HttpStatusCode.BadRequest => CateringFailureCodes.InvalidRequest,
                    _ => CateringFailureCodes.StoreUnavailable,
                };
                if (code == CateringFailureCodes.StoreUnavailable)
                    logger.LogError("GeekRepository answered {Status} for PUT repo/catering/locations/{Id}.", (int)response.StatusCode, id);
                return CateringLocationWrite.Fail(message ?? "The location update failed.", code);
            }

            var saved = await Read<CateringLocation>(response, ct);
            return saved is null
                ? CateringLocationWrite.Fail("GeekRepository answered an empty body.", CateringFailureCodes.StoreUnavailable)
                : CateringLocationWrite.Ok(saved);
        }
    }

    public async Task<Result<IReadOnlyList<CateringDeliveryZone>>> ListZonesAsync(Guid locationId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<CateringDeliveryZone>>(HttpMethod.Get, $"repo/catering/zones?locationId={locationId}", null, null, ct));

    public Task<Result<CateringDeliveryZone>> CreateZoneAsync(CreateCateringDeliveryZoneCommand command, CancellationToken ct = default) =>
        SendAsync<CateringDeliveryZone>(HttpMethod.Post, "repo/catering/zones", command, null, ct);

    public async Task<Result<IReadOnlyList<CateringSpecialMenu>>> ListSpecialMenusAsync(Guid locationId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<CateringSpecialMenu>>(HttpMethod.Get, $"repo/catering/special-menus?locationId={locationId}", null, null, ct));

    public Task<Result<CateringSpecialMenu>> SaveSpecialMenuAsync(SaveCateringSpecialMenuCommand command, uint? version, CancellationToken ct = default) =>
        SendAsync<CateringSpecialMenu>(HttpMethod.Put, "repo/catering/special-menus", command, version?.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);

    public Task<Result<CateringSpecialMenu>> DeleteSpecialMenuAsync(Guid id, CancellationToken ct = default) =>
        SendAsync<CateringSpecialMenu>(HttpMethod.Delete, $"repo/catering/special-menus/{id}", null, null, ct);

    public Task<Result<CateringDeliveryZone>> DeleteZoneAsync(Guid id, CancellationToken ct = default) =>
        SendAsync<CateringDeliveryZone>(HttpMethod.Delete, $"repo/catering/zones/{id}", null, null, ct);

    private static Result<IReadOnlyList<T>> AsReadOnly<T>(Result<List<T>> result) =>
        result.IsSuccess
            ? Result<IReadOnlyList<T>>.Success(result.Value!)
            : Result<IReadOnlyList<T>>.Failure(result.Error ?? "The list failed.", result.ErrorCode ?? CateringFailureCodes.StoreUnavailable);

    private async Task<Result<T>> SendAsync<T>(HttpMethod method, string path, object? body, string? ifMatch, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (ifMatch is not null)
                request.Headers.TryAddWithoutValidation("If-Match", $"\"{ifMatch}\"");
            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");

            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var message = await ReadMessage(response, ct);
                return response.StatusCode switch
                {
                    HttpStatusCode.NotFound => Result<T>.Failure(message ?? "Not found.", CateringFailureCodes.NotFound),
                    HttpStatusCode.BadRequest => Result<T>.Failure(message ?? "GeekRepository refused the request.", CateringFailureCodes.InvalidRequest),
                    HttpStatusCode.Conflict => Result<T>.Failure(message ?? "The record changed. Reload it and try again.", CateringFailureCodes.Conflict),
                    _ => Unavailable<T>($"GeekRepository answered {(int)response.StatusCode}."),
                };
            }

            var value = await Read<T>(response, ct);
            if (value is not null) return Result<T>.Success(value);
            logger.LogError("GeekRepository answered an empty body for {Method} {Path}.", method.Method, path);
            return Unavailable<T>("GeekRepository answered an empty body.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "GeekRepository unreachable for {Method} {Path}.", method.Method, path);
            return Unavailable<T>("GeekRepository unreachable.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogError("GeekRepository timed out for {Method} {Path}.", method.Method, path);
            return Unavailable<T>("GeekRepository timed out.");
        }
        catch (JsonException)
        {
            logger.LogError("GeekRepository answered a body that did not parse for {Method} {Path}.", method.Method, path);
            return Unavailable<T>("GeekRepository answered a body that did not parse.");
        }
    }

    private static async Task<T?> Read<T>(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return default;
        return JsonSerializer.Deserialize<T>(text, JsonOpts);
    }

    private static async Task<string?> ReadMessage(HttpResponseMessage response, CancellationToken ct)
    {
        var text = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
        if (text.Length == 0) return null;
        return text.Length <= 300 ? text : text[..300];
    }

    private static Result<T> Unavailable<T>(string message) => Result<T>.Failure(message, CateringFailureCodes.StoreUnavailable);
}
