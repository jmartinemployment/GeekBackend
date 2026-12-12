using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// Where GeekAPI reaches Geek-POS (Track P3), read from the environment once. GeekAPI calls as the geek-cater machine client with
/// the pos.charge scope, and acts only for merchants a business's owner approved in Geek-POS. GEEK_POS_WEBHOOK_SECRET verifies the
/// events Geek-POS sends. With GEEK_POS_URL or CLIENT_SECRET_GEEKCATER unset, the payment routes say payments are not set up.
/// </summary>
public sealed record GeekPosSettings(Uri? ApiUrl, Uri TokenUrl, string ClientId, string? ClientSecret, string? WebhookSecret)
{
    public const string Scope = "pos.charge";

    public bool IsConfigured => ApiUrl is not null && !string.IsNullOrEmpty(ClientSecret);

    public static GeekPosSettings FromEnvironment() => From(Environment.GetEnvironmentVariable);

    public static GeekPosSettings From(Func<string, string?> read)
    {
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var url = Clean(read("GEEK_POS_URL"));
        Uri? api = null;
        if (url is not null && (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out api) || (api.Scheme != Uri.UriSchemeHttps && !api.IsLoopback)))
            throw new InvalidOperationException("GEEK_POS_URL must be an https address (http only for localhost).");
        var auth = (Clean(read("AUTH_URL")) ?? "https://auth.geekatyourspot.com").TrimEnd('/');
        return new GeekPosSettings(api, new Uri($"{auth}/connect/token"), Clean(read("GEEK_CATER_CLIENT_ID")) ?? "geek-cater",
            Clean(read("CLIENT_SECRET_GEEKCATER")), Clean(read("GEEK_POS_WEBHOOK_SECRET")));
    }
}

public sealed record GeekPosBindingStart(Guid RequestId, string ApproveUrl);
public sealed record GeekPosAccount(string Provider, string Environment, string Status, string? Detail);

/// <summary>A checkout for the caller's page (P3.7): the provider order the buyer approves, and the provider's public values.</summary>
public sealed record GeekPosCheckout(Guid SessionId, string Provider, string? ProviderOrderId, IReadOnlyDictionary<string, string> Client);

/// <summary>Money Geek-POS captured or refunded, as its payment.* events carry it.</summary>
public sealed record GeekPosPayment(Guid PaymentId, string Status, long AmountMinor, long RefundedMinor, long? FeeMinor, string? MethodSummary, string Reference);

/// <summary>Geek-POS as Geek-Cater uses it today: binding a business to its merchant, and connecting its payment account.</summary>
public interface IGeekPos
{
    bool IsConfigured { get; }
    Task<Result<GeekPosBindingStart>> StartBindingAsync(Guid businessId, string name, string returnUrl, CancellationToken ct);
    /// <summary>The merchant Geek-POS granted for this business, or null when none is.</summary>
    Task<Result<Guid?>> GetBindingAsync(Guid businessId, CancellationToken ct);
    /// <summary>The provider's onboarding link; Conflict when the account is already connected.</summary>
    Task<Result<string>> StartOnboardingAsync(Guid merchantId, string returnUrl, CancellationToken ct);
    Task<Result<IReadOnlyList<GeekPosAccount>>> AccountsAsync(Guid merchantId, CancellationToken ct);

    /// <summary>P3.7: a checkout for a job, naming the client and the invoice it pays in Geek-Accounting so Geek-POS settles it there.</summary>
    Task<Result<GeekPosCheckout>> CreateCheckoutAsync(Guid merchantId, long amountMinor, string reference, string? description,
        string? accountingCustomerId, string? accountingInvoiceId, string idempotencyKey, CancellationToken ct) =>
        Task.FromResult(Result<GeekPosCheckout>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    Task<Result<GeekPosPayment>> CaptureAsync(Guid merchantId, Guid sessionId, string idempotencyKey, CancellationToken ct) =>
        Task.FromResult(Result<GeekPosPayment>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    /// <summary>P3.6: full or part, with a reason. A captured payment is refunded, never voided.</summary>
    Task<Result<GeekPosPayment>> RefundAsync(Guid merchantId, Guid paymentId, long? amountMinor, string? reason, string idempotencyKey, CancellationToken ct) =>
        Task.FromResult(Result<GeekPosPayment>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));
}

/// <summary>The geek-cater token for Geek-POS: client credentials with pos.charge, kept until shortly before it expires.</summary>
public sealed class GeekPosMachineToken(IHttpClientFactory httpFactory, GeekPosSettings settings, TimeProvider clock)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public async Task<string> GetAsync(bool renew, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!renew && _token is not null && clock.GetUtcNow() < _expiresAt) return _token;
            using var client = httpFactory.CreateClient(nameof(GeekPosMachineToken));
            using var response = await client.PostAsync(settings.TokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = settings.ClientId,
                ["client_secret"] = settings.ClientSecret ?? "",
                ["scope"] = GeekPosSettings.Scope,
            }), ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"GeekOAuth refused the Geek-Cater token for Geek-POS ({(int)response.StatusCode}).");
            var parsed = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
            _token = parsed?["access_token"]?.GetValue<string>() ?? throw new InvalidOperationException("GeekOAuth answered no token for Geek-POS.");
            var seconds = parsed["expires_in"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 300;
            _expiresAt = clock.GetUtcNow().AddSeconds(seconds) - TimeSpan.FromSeconds(60);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed class HttpGeekPos(HttpClient http, GeekPosSettings settings, GeekPosMachineToken tokens) : IGeekPos
{
    public bool IsConfigured => settings.IsConfigured;

    public async Task<Result<GeekPosBindingStart>> StartBindingAsync(Guid businessId, string name, string returnUrl, CancellationToken ct)
    {
        var sent = await SendAsync(HttpMethod.Post, "v1/bindings",
            new JsonObject { ["businessRef"] = businessId.ToString(), ["suggestedName"] = name, ["returnUrl"] = returnUrl }, $"bind-{businessId:N}-{Guid.NewGuid():N}", ct);
        if (!sent.IsSuccess) return Result<GeekPosBindingStart>.Failure(sent.Error!, sent.ErrorCode!);
        return Result<GeekPosBindingStart>.Success(new GeekPosBindingStart(
            Guid.Parse(sent.Value!["requestId"]!.GetValue<string>()), sent.Value["approveUrl"]!.GetValue<string>()));
    }

    public async Task<Result<Guid?>> GetBindingAsync(Guid businessId, CancellationToken ct)
    {
        var read = await SendAsync(HttpMethod.Get, $"v1/bindings?businessRef={businessId}", null, null, ct);
        if (!read.IsSuccess) return read.ErrorCode == CateringFailureCodes.NotFound ? Result<Guid?>.Success(null) : Result<Guid?>.Failure(read.Error!, read.ErrorCode!);
        return Result<Guid?>.Success(Guid.Parse(read.Value!["merchantId"]!.GetValue<string>()));
    }

    public async Task<Result<string>> StartOnboardingAsync(Guid merchantId, string returnUrl, CancellationToken ct)
    {
        var sent = await SendAsync(HttpMethod.Post, $"v1/merchants/{merchantId}/onboarding", new JsonObject { ["returnUrl"] = returnUrl },
            $"onboard-{merchantId:N}-{Guid.NewGuid():N}", ct);
        return sent.IsSuccess ? Result<string>.Success(sent.Value!["actionUrl"]!.GetValue<string>()) : Result<string>.Failure(sent.Error!, sent.ErrorCode!);
    }

    public async Task<Result<IReadOnlyList<GeekPosAccount>>> AccountsAsync(Guid merchantId, CancellationToken ct)
    {
        var read = await SendAsync(HttpMethod.Get, $"v1/merchants/{merchantId}/onboarding", null, null, ct);
        if (!read.IsSuccess) return Result<IReadOnlyList<GeekPosAccount>>.Failure(read.Error!, read.ErrorCode!);
        var accounts = read.Value is JsonArray list
            ? list.OfType<JsonObject>().Select(a => new GeekPosAccount(a["provider"]!.GetValue<string>(), a["environment"]!.GetValue<string>(),
                a["status"]!.GetValue<string>(), a["detail"]?.GetValue<string>())).ToList()
            : [];
        return Result<IReadOnlyList<GeekPosAccount>>.Success(accounts);
    }

    public async Task<Result<GeekPosCheckout>> CreateCheckoutAsync(Guid merchantId, long amountMinor, string reference, string? description,
        string? accountingCustomerId, string? accountingInvoiceId, string idempotencyKey, CancellationToken ct)
    {
        var sent = await SendAsync(HttpMethod.Post, $"v1/merchants/{merchantId}/checkout-sessions", new JsonObject
        {
            ["amountMinor"] = amountMinor,
            ["currency"] = "USD",
            ["reference"] = reference,
            ["description"] = description,
            ["accountingCustomerId"] = accountingCustomerId,
            ["accountingInvoiceId"] = accountingInvoiceId,
        }, idempotencyKey, ct);
        if (!sent.IsSuccess) return Result<GeekPosCheckout>.Failure(sent.Error!, sent.ErrorCode!);
        var values = sent.Value!["client"]?["values"] as JsonObject;
        return Result<GeekPosCheckout>.Success(new GeekPosCheckout(Guid.Parse(sent.Value["sessionId"]!.GetValue<string>()),
            sent.Value["provider"]!.GetValue<string>(), sent.Value["providerOrderId"]?.GetValue<string>(),
            values?.ToDictionary(kv => kv.Key, kv => kv.Value?.GetValue<string>() ?? "") ?? []));
    }

    public async Task<Result<GeekPosPayment>> CaptureAsync(Guid merchantId, Guid sessionId, string idempotencyKey, CancellationToken ct)
    {
        var sent = await SendAsync(HttpMethod.Post, $"v1/merchants/{merchantId}/sessions/{sessionId}/capture", new JsonObject(), idempotencyKey, ct);
        return sent.IsSuccess ? Result<GeekPosPayment>.Success(Payment(sent.Value!)) : Result<GeekPosPayment>.Failure(sent.Error!, sent.ErrorCode!);
    }

    public async Task<Result<GeekPosPayment>> RefundAsync(Guid merchantId, Guid paymentId, long? amountMinor, string? reason, string idempotencyKey, CancellationToken ct)
    {
        var sent = await SendAsync(HttpMethod.Post, $"v1/merchants/{merchantId}/payments/{paymentId}/refunds",
            new JsonObject { ["amountMinor"] = amountMinor, ["reason"] = reason }, idempotencyKey, ct);
        return sent.IsSuccess ? Result<GeekPosPayment>.Success(Payment(sent.Value!["payment"]!)) : Result<GeekPosPayment>.Failure(sent.Error!, sent.ErrorCode!);
    }

    private static GeekPosPayment Payment(JsonNode p) => new(Guid.Parse(p["paymentId"]!.GetValue<string>()), p["status"]!.GetValue<string>(),
        p["amountMinor"]!.GetValue<long>(), p["refundedMinor"]?.GetValue<long>() ?? 0, p["feeMinor"]?.GetValue<long?>(), p["methodSummary"]?.GetValue<string>(),
        p["reference"]?.GetValue<string>() ?? "");

    private async Task<Result<JsonNode>> SendAsync(HttpMethod method, string path, JsonNode? body, string? idempotencyKey, CancellationToken ct)
    {
        if (!settings.IsConfigured) return Result<JsonNode>.Failure("Payments are not set up on GeekAPI.", CateringFailureCodes.StoreUnavailable);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(method, new Uri(settings.ApiUrl!, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(attempt > 0, ct));
            if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct);
            }
            catch (HttpRequestException ex)
            {
                return Result<JsonNode>.Failure($"Geek-POS could not be reached ({ex.Message}).", CateringFailureCodes.StoreUnavailable);
            }
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;
                var text = await response.Content.ReadAsStringAsync(ct);
                var json = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
                if (response.IsSuccessStatusCode) return Result<JsonNode>.Success(json ?? new JsonObject());
                var detail = json?["detail"]?.GetValue<string>() ?? $"Geek-POS answered {(int)response.StatusCode}.";
                var code = response.StatusCode switch
                {
                    HttpStatusCode.NotFound => CateringFailureCodes.NotFound,
                    HttpStatusCode.Conflict => CateringFailureCodes.Conflict,
                    HttpStatusCode.BadRequest => CateringFailureCodes.InvalidRequest,
                    HttpStatusCode.Forbidden => CateringFailureCodes.NotConnected,
                    _ => CateringFailureCodes.StoreUnavailable,
                };
                return Result<JsonNode>.Failure(detail, code);
            }
        }
        return Result<JsonNode>.Failure("GeekOAuth's token was refused by Geek-POS.", CateringFailureCodes.StoreUnavailable);
    }
}
