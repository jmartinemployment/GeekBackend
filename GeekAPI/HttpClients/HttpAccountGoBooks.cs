using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// Where GeekAPI reaches Geek Accounting (AccountGo). Read from the environment once at start.
/// GEEK_ACCOUNTING_URL and GEEK_ACCOUNTING_KEY both set, or neither. The rest are optional.
/// </summary>
public sealed record AccountGoSettings(
    Uri? ApiUrl,
    string? IntegrationKey,
    string ActorEmail,
    string? OrgSlug,
    string? TaxId)
{
    public const string DefaultActorEmail = "demo@geekatyourspot.com";

    public bool IsConfigured => ApiUrl is not null && !string.IsNullOrEmpty(IntegrationKey);

    public static AccountGoSettings FromEnvironment() => From(Environment.GetEnvironmentVariable);

    public static AccountGoSettings From(Func<string, string?> read)
    {
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var url = Clean(read("GEEK_ACCOUNTING_URL"));
        var key = Clean(read("GEEK_ACCOUNTING_KEY"));
        if ((url is null) != (key is null))
            throw new InvalidOperationException("GEEK_ACCOUNTING_URL and GEEK_ACCOUNTING_KEY must both be set, or neither.");
        Uri? api = null;
        if (url is not null)
        {
            if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out api)
                || (api.Scheme != Uri.UriSchemeHttps && !api.IsLoopback))
                throw new InvalidOperationException("GEEK_ACCOUNTING_URL must be an https address (http only for localhost).");
        }
        return new AccountGoSettings(
            api,
            key,
            (Clean(read("GEEK_ACCOUNTING_ACTOR_EMAIL")) ?? DefaultActorEmail).ToLowerInvariant(),
            Clean(read("GEEK_ACCOUNTING_ORG_SLUG")),
            Clean(read("GEEK_ACCOUNTING_TAX_ID")));
    }
}

/// <summary>
/// One AccountGo session for the whole process, so each call does not sign in again first.
/// The token is kept for ten minutes and minted again only when it lapses or AccountGo refuses it.
/// </summary>
public sealed class AccountGoSessionCache(TimeProvider clock)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AccountGoSession? _current;

    public async Task<AccountGoSession> GetAsync(Func<CancellationToken, Task<AccountGoSession>> mint, bool renew, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            if (!renew && _current is { } held && held.ExpiresAt > now)
                return held;
            _current = await mint(ct).ConfigureAwait(false);
            return _current;
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed record AccountGoSession(string Token, string OrgSlug, DateTimeOffset ExpiresAt);

public sealed class HttpAccountGoBooks(
    HttpClient http,
    AccountGoSettings settings,
    AccountGoSessionCache sessions,
    TimeProvider clock,
    ILogger<HttpAccountGoBooks> logger) : IAccountGoBooks
{
    public const string IntegrationKeyHeader = "X-Catering-Integration-Key";
    public const string OrgHeader = "X-AccountGo-Org";
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public bool IsConfigured => settings.IsConfigured;

    public string? TaxId => settings.TaxId;

    public async Task<Result<string>> CreateCustomerAsync(AccountGoCustomerDraft customer, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["name"] = customer.Name,
            ["email"] = string.IsNullOrWhiteSpace(customer.Email) ? null : customer.Email.Trim(),
        };
        var saved = await PostAsync("api/Sales/SaveClient", body, ct).ConfigureAwait(false);
        if (!saved.IsSuccess)
            return Result<string>.Failure(saved.Error!, saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var id = saved.Value!["id"]?.GetValue<string>();
        return string.IsNullOrWhiteSpace(id)
            ? Result<string>.Failure("Geek Accounting saved the customer and answered no id.", CateringFailureCodes.StoreUnavailable)
            : Result<string>.Success(id);
    }

    public async Task<Result<AccountGoInvoiceRef>> CreateDraftInvoiceAsync(AccountGoInvoiceDraft invoice, CancellationToken ct = default)
    {
        var lines = new JsonArray();
        foreach (var line in invoice.Lines)
        {
            lines.Add(new JsonObject
            {
                ["itemDescription"] = line.Description,
                ["quantity"] = line.Quantity,
                ["amount"] = line.UnitAmount,
                ["discount"] = 0m,
                ["taxId"] = line.TaxId,
            });
        }
        var body = new JsonObject
        {
            ["customerId"] = invoice.CustomerId,
            ["invoiceDate"] = invoice.InvoiceDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["referenceNo"] = invoice.ReferenceNo,
            ["notes"] = invoice.Notes,
            ["status"] = "Draft",
            ["salesInvoiceLines"] = lines,
        };
        var saved = await PostAsync("api/Sales/SaveSalesInvoice", body, ct).ConfigureAwait(false);
        if (!saved.IsSuccess)
            return Result<AccountGoInvoiceRef>.Failure(saved.Error!, saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var id = saved.Value!["id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id))
            return Result<AccountGoInvoiceRef>.Failure("Geek Accounting saved the invoice and answered no id.", CateringFailureCodes.StoreUnavailable);
        var number = saved.Value["no"] is JsonValue no && no.TryGetValue<string>(out var text) ? text : null;
        return Result<AccountGoInvoiceRef>.Success(new AccountGoInvoiceRef(id, number));
    }

    private async Task<Result<JsonObject>> PostAsync(string path, JsonObject body, CancellationToken ct)
    {
        if (!settings.IsConfigured)
            return Result<JsonObject>.Failure("Geek Accounting is not connected to GeekAPI (GEEK_ACCOUNTING_URL).", CateringFailureCodes.StoreUnavailable);
        try
        {
            var session = await sessions.GetAsync(MintAsync, renew: false, ct).ConfigureAwait(false);
            var (status, text) = await SendAsync(path, body, session, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.Unauthorized)
            {
                session = await sessions.GetAsync(MintAsync, renew: true, ct).ConfigureAwait(false);
                (status, text) = await SendAsync(path, body, session, ct).ConfigureAwait(false);
            }
            if ((int)status is < 200 or > 299)
            {
                var code = status == HttpStatusCode.BadRequest ? CateringFailureCodes.InvalidRequest : CateringFailureCodes.StoreUnavailable;
                if (code == CateringFailureCodes.StoreUnavailable)
                    logger.LogError("Geek Accounting answered {Status} for POST {Path}.", (int)status, path);
                return Result<JsonObject>.Failure($"Geek Accounting refused the request ({(int)status}): {Trim(text)}", code);
            }
            return JsonNode.Parse(text) is JsonObject parsed
                ? Result<JsonObject>.Success(parsed)
                : Result<JsonObject>.Failure("Geek Accounting answered a body that is not an object.", CateringFailureCodes.StoreUnavailable);
        }
        catch (AccountGoSessionException ex)
        {
            return Result<JsonObject>.Failure(ex.Message, CateringFailureCodes.StoreUnavailable);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Geek Accounting unreachable for POST {Path}.", path);
            return Result<JsonObject>.Failure("Geek Accounting is unreachable.", CateringFailureCodes.StoreUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogError("Geek Accounting timed out for POST {Path}.", path);
            return Result<JsonObject>.Failure("Geek Accounting timed out.", CateringFailureCodes.StoreUnavailable);
        }
        catch (JsonException)
        {
            return Result<JsonObject>.Failure("Geek Accounting answered a body that did not parse.", CateringFailureCodes.StoreUnavailable);
        }
    }

    private async Task<(HttpStatusCode Status, string Text)> SendAsync(string path, JsonObject body, AccountGoSession session, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(settings.ApiUrl!, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        request.Headers.Add(OrgHeader, session.OrgSlug);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(body.ToJsonString(JsonOpts), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    private async Task<AccountGoSession> MintAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(settings.ApiUrl!, "api/integrations/catering/session"));
        request.Headers.Add(IntegrationKeyHeader, settings.IntegrationKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(
            new JsonObject { ["email"] = settings.ActorEmail }.ToJsonString(JsonOpts), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogError("Geek Accounting refused the catering session ({Status}).", (int)response.StatusCode);
            throw new AccountGoSessionException($"Geek Accounting refused the catering session ({(int)response.StatusCode}): {Trim(text)}");
        }
        var parsed = JsonNode.Parse(text) as JsonObject
            ?? throw new AccountGoSessionException("Geek Accounting answered a session that is not an object.");
        var token = parsed["accessToken"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(token))
            throw new AccountGoSessionException("Geek Accounting answered a session with no access token.");
        var slugs = (parsed["organizations"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(org => org["slug"]?.GetValue<string>())
            .Where(slug => !string.IsNullOrWhiteSpace(slug))
            .Select(slug => slug!)
            .ToList();
        var orgSlug = settings.OrgSlug is { } wanted
            ? slugs.FirstOrDefault(slug => string.Equals(slug, wanted, StringComparison.OrdinalIgnoreCase))
            : slugs.FirstOrDefault();
        if (orgSlug is null)
            throw new AccountGoSessionException(settings.OrgSlug is null
                ? $"{settings.ActorEmail} has no Geek Accounting workspace."
                : $"{settings.ActorEmail} is not a member of the Geek Accounting workspace {settings.OrgSlug}.");
        return new AccountGoSession(token, orgSlug, clock.GetUtcNow().Add(SessionLifetime));
    }

    private static string Trim(string text)
    {
        var value = string.IsNullOrWhiteSpace(text) ? "no detail" : text.Trim();
        return value.Length > 300 ? value[..300] : value;
    }
}

public sealed class AccountGoSessionException(string message) : Exception(message);
