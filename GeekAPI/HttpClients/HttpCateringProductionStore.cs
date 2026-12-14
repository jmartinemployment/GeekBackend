using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

public sealed class HttpCateringProductionStore(HttpClient http, ILogger<HttpCateringProductionStore> logger) : ICateringProductionStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public Task<Result<IReadOnlyList<CateringStation>>> ListStationsAsync(Guid locationId, CancellationToken ct = default) =>
        SendList<CateringStation>(HttpMethod.Get, $"repo/catering/stations?locationId={locationId}", null, ct);

    public Task<Result<CateringStation>> SaveStationAsync(SaveCateringStationCommand command, CancellationToken ct = default) =>
        Send<CateringStation>(HttpMethod.Post, "repo/catering/stations", command, ct);

    public Task<Result<IReadOnlyList<CateringRecipe>>> ListRecipesAsync(Guid locationId, CancellationToken ct = default) =>
        SendList<CateringRecipe>(HttpMethod.Get, $"repo/catering/recipes?locationId={locationId}", null, ct);

    public Task<Result<CateringRecipe>> SaveRecipeAsync(SaveCateringRecipeCommand command, CancellationToken ct = default) =>
        Send<CateringRecipe>(HttpMethod.Put, "repo/catering/recipes", command, ct);

    public Task<Result<IReadOnlyList<CateringKitchenStop>>> KitchenDayAsync(DateOnly date, CancellationToken ct = default) =>
        SendList<CateringKitchenStop>(HttpMethod.Get, $"repo/catering/kitchen?date={date:yyyy-MM-dd}", null, ct);

    public Task<Result<IReadOnlyList<CateringDriverStop>>> DriverDayAsync(DateOnly date, string? driverId = null, CancellationToken ct = default) =>
        SendList<CateringDriverStop>(HttpMethod.Get,
            driverId is null ? $"repo/catering/drive?date={date:yyyy-MM-dd}" : $"repo/catering/drive?date={date:yyyy-MM-dd}&driver={Uri.EscapeDataString(driverId)}", null, ct);

    public Task<Result<IReadOnlyList<CateringTaskCheck>>> CheckPrepAsync(Guid jobId, CheckCateringPrepCommand command, CancellationToken ct = default) =>
        SendList<CateringTaskCheck>(HttpMethod.Put, $"repo/catering/jobs/{jobId}/prep-checks", command, ct);

    public Task<Result<int>> RecordPrintsAsync(RecordCateringPrintsCommand command, CancellationToken ct = default) =>
        Send<int>(HttpMethod.Post, "repo/catering/prints", command, ct);

    public Task<Result<CateringDriverAssignment>> AssignDriverAsync(Guid jobId, AssignCateringDriverCommand command, CancellationToken ct = default) =>
        Send<CateringDriverAssignment>(HttpMethod.Put, $"repo/catering/jobs/{jobId}/driver", command, ct);

    public Task<Result<int>> OrderStopsAsync(OrderCateringStopsCommand command, CancellationToken ct = default) =>
        Send<int>(HttpMethod.Put, "repo/catering/drive/order", command, ct);

    public Task<Result<CateringStopTimes>> StopStepAsync(Guid jobId, CateringStopStepCommand command, CancellationToken ct = default) =>
        Send<CateringStopTimes>(HttpMethod.Post, $"repo/catering/jobs/{jobId}/stop", command, ct);

    public Task<Result<CateringDeliveryProof>> RecordProofAsync(Guid fulfillmentId, RecordCateringProofCommand command, CancellationToken ct = default) =>
        Send<CateringDeliveryProof>(HttpMethod.Post, $"repo/catering/jobs/{fulfillmentId}/proof", command, ct);

    public Task<Result<CateringDeliveryProof>> VoidProofAsync(Guid proofId, VoidCateringProofCommand command, CancellationToken ct = default) =>
        Send<CateringDeliveryProof>(HttpMethod.Post, $"repo/catering/proofs/{proofId}/void", command, ct);

    private async Task<Result<IReadOnlyList<T>>> SendList<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var result = await Send<List<T>>(method, path, body, ct);
        return result.IsSuccess
            ? Result<IReadOnlyList<T>>.Success(result.Value!)
            : Result<IReadOnlyList<T>>.Failure(result.Error ?? "The list failed.", result.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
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
                    _ => CateringFailureCodes.StoreUnavailable,
                };
                if (code == CateringFailureCodes.StoreUnavailable)
                    logger.LogError("GeekRepository answered {Status} for {Method} {Path}.", (int)response.StatusCode, method.Method, path);
                var message = string.IsNullOrWhiteSpace(text) ? "GeekRepository refused the request." : text.Trim();
                if (message.Length > 300) message = message[..300];
                return Result<T>.Failure(message, code);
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
            logger.LogError("GeekRepository timed out for {Method} {Path}.", method.Method, path);
            return Result<T>.Failure("GeekRepository timed out.", CateringFailureCodes.StoreUnavailable);
        }
        catch (JsonException)
        {
            return Result<T>.Failure("GeekRepository answered a body that did not parse.", CateringFailureCodes.StoreUnavailable);
        }
    }
}
