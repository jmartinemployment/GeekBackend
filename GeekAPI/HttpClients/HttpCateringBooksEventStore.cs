using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>repo/catering/books over the GeekRepository client (Track P2.2). The active business rides on the business header.</summary>
public sealed class HttpCateringBooksEventStore(HttpClient http, ILogger<HttpCateringBooksEventStore> logger) : ICateringBooksEventStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public Task<Result<CateringBooksEventResult>> ApplyAsync(CateringBooksEvent booksEvent, CancellationToken ct = default) =>
        Send<CateringBooksEventResult>(HttpMethod.Post, "repo/catering/books/events", booksEvent, ct);

    public Task<Result<CateringBooksEventResult>> ApplyPosEventAsync(CateringPosEvent posEvent, CancellationToken ct = default) =>
        Send<CateringBooksEventResult>(HttpMethod.Post, "repo/catering/books/pos-events", posEvent, ct);

    public Task<Result<bool>> SeedCustomerAsync(SeedBooksCustomerCommand command, CancellationToken ct = default) =>
        Send<bool>(HttpMethod.Put, "repo/catering/books/customers", command, ct);

    public Task<Result<int>> SeedTaxesAsync(IReadOnlyList<CateringBooksTax> taxes, CancellationToken ct = default) =>
        Send<int>(HttpMethod.Put, "repo/catering/books/taxes", taxes, ct);

    public Task<Result<CateringTaxSettings>> TaxSettingsAsync(CancellationToken ct = default) =>
        Send<CateringTaxSettings>(HttpMethod.Get, "repo/catering/books/tax-categories", null, ct);

    public Task<Result<CateringTaxSettings>> SetTaxCategoryAsync(SetCateringTaxCategoryCommand command, CancellationToken ct = default) =>
        Send<CateringTaxSettings>(HttpMethod.Put, "repo/catering/books/tax-categories", command, ct);

    public async Task<Result<IReadOnlyList<CateringBooksInvoice>>> JobInvoicesAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var result = await Send<List<CateringBooksInvoice>>(HttpMethod.Get, $"repo/catering/books/jobs/{fulfillmentId}/invoices", null, ct);
        return result.IsSuccess
            ? Result<IReadOnlyList<CateringBooksInvoice>>.Success(result.Value!)
            : Result<IReadOnlyList<CateringBooksInvoice>>.Failure(result.Error!, result.ErrorCode!);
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
