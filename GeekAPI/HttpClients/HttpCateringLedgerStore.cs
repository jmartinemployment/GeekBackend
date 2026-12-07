using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

public sealed class HttpCateringLedgerStore(HttpClient http, ILogger<HttpCateringLedgerStore> logger) : ICateringLedgerStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public Task<Result<IReadOnlyList<CateringAccount>>> ListAccountsAsync(CancellationToken ct = default) =>
        SendList<CateringAccount>(HttpMethod.Get, "repo/catering/accounts", null, ct);

    public Task<Result<CateringAccount>> GetAccountAsync(Guid id, CancellationToken ct = default) =>
        Send<CateringAccount>(HttpMethod.Get, $"repo/catering/accounts/{id}", null, ct);

    public Task<Result<CateringAccount>> UpdateAccountAsync(Guid id, UpdateCateringAccountCommand command, CancellationToken ct = default) =>
        Send<CateringAccount>(HttpMethod.Put, $"repo/catering/accounts/{id}", command, ct);

    public Task<Result<CateringJobMoney>> JobMoneyAsync(Guid fulfillmentId, CancellationToken ct = default) =>
        Send<CateringJobMoney>(HttpMethod.Get, $"repo/catering/jobs/{fulfillmentId}/money", null, ct);

    public Task<Result<CateringPayment>> RecordPaymentAsync(Guid fulfillmentId, RecordCateringPaymentCommand command, CancellationToken ct = default) =>
        Send<CateringPayment>(HttpMethod.Post, $"repo/catering/jobs/{fulfillmentId}/payments", command, ct);

    public Task<Result<CateringPayment>> VoidPaymentAsync(Guid paymentId, VoidCateringPaymentCommand command, CancellationToken ct = default) =>
        Send<CateringPayment>(HttpMethod.Post, $"repo/catering/payments/{paymentId}/void", command, ct);

    public Task<Result<IReadOnlyList<CateringDocumentInfo>>> ListFulfillmentDocumentsAsync(Guid fulfillmentId, CancellationToken ct = default) =>
        SendList<CateringDocumentInfo>(HttpMethod.Get, $"repo/catering/jobs/{fulfillmentId}/documents", null, ct);

    public Task<Result<IReadOnlyList<CateringDocumentInfo>>> ListProposalDocumentsAsync(Guid proposalVersionId, CancellationToken ct = default) =>
        SendList<CateringDocumentInfo>(HttpMethod.Get, $"repo/catering/proposals/{proposalVersionId}/documents", null, ct);

    public Task<Result<CateringDocumentInfo>> SaveDocumentAsync(SaveCateringDocumentCommand command, CancellationToken ct = default) =>
        Send<CateringDocumentInfo>(HttpMethod.Post, "repo/catering/documents", command, ct);

    public Task<Result<CateringDocumentFile>> GetDocumentAsync(Guid id, CancellationToken ct = default) =>
        Send<CateringDocumentFile>(HttpMethod.Get, $"repo/catering/documents/{id}", null, ct);

    public Task<Result<CateringAccount>> LinkAccountGoCustomerAsync(Guid accountId, LinkAccountGoCustomerCommand command, CancellationToken ct = default) =>
        Send<CateringAccount>(HttpMethod.Put, $"repo/catering/accounts/{accountId}/account-go-customer", command, ct);

    public Task<Result<IReadOnlyList<CateringBooksDocument>>> ListBooksDocumentsAsync(Guid fulfillmentId, CancellationToken ct = default) =>
        SendList<CateringBooksDocument>(HttpMethod.Get, $"repo/catering/jobs/{fulfillmentId}/books-documents", null, ct);

    public Task<Result<CateringBooksDocument>> SaveBooksDocumentAsync(SaveCateringBooksDocumentCommand command, CancellationToken ct = default) =>
        Send<CateringBooksDocument>(HttpMethod.Post, "repo/catering/books-documents", command, ct);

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
                    HttpStatusCode.Conflict => CateringFailureCodes.Conflict,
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
