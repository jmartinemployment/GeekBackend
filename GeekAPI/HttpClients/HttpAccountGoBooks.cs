using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GeekAPI.Auth;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// Where GeekAPI reaches Geek-Accounting (P2.1), read from the environment once at start. GeekAPI calls as the geek-cater machine
/// client (GeekOAuth client credentials, scope accounting.integration); each business reaches only the workspace its admin granted.
/// It is connected only when GEEK_ACCOUNTING_URL and CLIENT_SECRET_GEEKCATER are both set; with either missing, every route says
/// Geek-Accounting is not set up rather than stopping GeekAPI. No shared integration key and no hard-wired person remain.
/// </summary>
public sealed record AccountGoSettings(Uri? ApiUrl, Uri TokenUrl, string ClientId, string? ClientSecret)
{
    public const string Scope = "accounting.integration";

    public bool IsConfigured => ApiUrl is not null && !string.IsNullOrEmpty(ClientSecret);

    public static AccountGoSettings FromEnvironment() => From(Environment.GetEnvironmentVariable);

    public static AccountGoSettings From(Func<string, string?> read)
    {
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var url = Clean(read("GEEK_ACCOUNTING_URL"));
        var secret = Clean(read("CLIENT_SECRET_GEEKCATER"));
        Uri? api = null;
        if (url is not null && (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out api)
            || (api.Scheme != Uri.UriSchemeHttps && !api.IsLoopback)))
            throw new InvalidOperationException("GEEK_ACCOUNTING_URL must be an https address (http only for localhost).");
        var auth = (Clean(read("AUTH_URL")) ?? "https://auth.geekatyourspot.com").TrimEnd('/');
        return new AccountGoSettings(api, new Uri($"{auth}/connect/token"), Clean(read("GEEK_CATER_CLIENT_ID")) ?? "geek-cater", secret);
    }
}

/// <summary>
/// The geek-cater machine token (P2.1): one GeekOAuth client-credentials token, kept until shortly before it expires. It names no
/// person and no workspace; which workspace a call reaches is decided by Geek-Accounting from the business's grant.
/// </summary>
public sealed class AccountGoMachineToken(IHttpClientFactory httpFactory, AccountGoSettings settings, TimeProvider clock, ILogger<AccountGoMachineToken> logger)
{
    private static readonly TimeSpan ExpiryGuard = TimeSpan.FromSeconds(60);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public async Task<string> GetAsync(bool renew, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!renew && _token is not null && clock.GetUtcNow() < _expiresAt) return _token;
            using var client = httpFactory.CreateClient(nameof(AccountGoMachineToken));
            using var response = await client.PostAsync(settings.TokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = settings.ClientId,
                ["client_secret"] = settings.ClientSecret ?? "",
                ["scope"] = AccountGoSettings.Scope,
            }), ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // Never log the body: it can echo the secret back.
                logger.LogError("GeekOAuth refused the geek-cater token ({Status}).", (int)response.StatusCode);
                throw new AccountGoSessionException($"GeekOAuth refused the Geek-Cater machine token ({(int)response.StatusCode}).");
            }
            var parsed = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
            _token = parsed?["access_token"]?.GetValue<string>()
                ?? throw new AccountGoSessionException("GeekOAuth answered no Geek-Cater machine token.");
            var seconds = parsed["expires_in"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 300;
            _expiresAt = clock.GetUtcNow().AddSeconds(seconds) - ExpiryGuard;
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// Geek-Accounting for the active business (P2.1): every call carries the geek-cater machine token, the business's granted workspace
/// (X-AccountGo-Org) and the business (X-Geek-Cater-Business). Geek-Accounting answers 403 for any workspace that business was not granted.
/// </summary>
public sealed class HttpAccountGoBooks(
    HttpClient http,
    AccountGoSettings settings,
    AccountGoMachineToken tokens,
    ICateringBusinessContext active,
    ICateringBusinessStore businesses,
    ILogger<HttpAccountGoBooks> logger) : IAccountGoBooks
{
    public const string OrgHeader = "X-AccountGo-Org";
    public const string BusinessHeader = "X-Geek-Cater-Business";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public bool IsConfigured => settings.IsConfigured;

    private static DateOnly? DateOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length >= 10
            && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    public async Task<Result<IReadOnlyList<AccountGoTax>>> ListTaxesAsync(CancellationToken ct = default)
    {
        var read = await SendJsonAsync(HttpMethod.Get, "api/Tax", null, ct).ConfigureAwait(false);
        if (!read.IsSuccess) return Result<IReadOnlyList<AccountGoTax>>.Failure(read.Error!, read.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        if (read.Value is not JsonArray rows)
            return Result<IReadOnlyList<AccountGoTax>>.Failure("Geek-Accounting answered a tax list that is not a list.", CateringFailureCodes.StoreUnavailable);
        var taxes = rows.OfType<JsonObject>()
            .Select(row => row["id"]?.ToString() is { Length: > 0 } id
                ? new AccountGoTax(id, row["taxCode"]?.GetValue<string?>(), row["taxName"]?.GetValue<string?>() ?? id,
                    row["rate"] is JsonValue rate && rate.TryGetValue<decimal>(out var r) ? r : 0m,
                    row["isActive"] is not JsonValue active || !active.TryGetValue<bool>(out var a) || a,
                    DateOf(row["effectiveFrom"]), DateOf(row["retiredFrom"]),
                    row["replacedByTaxId"] is JsonValue next && next.TryGetValue<string>(out var n) && n.Length > 0 ? n : null)
                : null)
            .OfType<AccountGoTax>()
            .ToList();
        return Result<IReadOnlyList<AccountGoTax>>.Success(taxes);
    }

    public async Task<Result<SeedBooksCustomerCommand>> SaveCustomerAsync(SaveCateringCustomerCommand customer, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["name"] = customer.Name?.Trim(),
            ["email"] = Blank(customer.Email),
            ["phone"] = Blank(customer.Phone),
        };
        if (!string.IsNullOrWhiteSpace(customer.Id))
            body["id"] = customer.Id.Trim();
        var saved = await PostAsync("api/Sales/SaveClient", body, ct).ConfigureAwait(false);
        return saved.IsSuccess
            ? ReadCustomer(saved.Value!)
            : Result<SeedBooksCustomerCommand>.Failure(saved.Error!, saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    public async Task<Result<SeedBooksCustomerCommand>> SaveContactAsync(string customerId, SaveCateringContactCommand contact, CancellationToken ct = default)
    {
        var name = (contact.Name ?? "").Trim();
        var parts = name.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var body = new JsonObject
        {
            ["firstName"] = parts.Length > 0 ? parts[0] : null,
            ["lastName"] = parts.Length > 1 ? parts[1] : null,
            ["email"] = Blank(contact.Email),
            ["phone"] = Blank(contact.Phone),
            ["isPrimary"] = contact.IsPrimary,
            ["isBillTo"] = contact.IsBillTo,
            // Null keeps the role Geek-Accounting has; "" clears it.
            ["role"] = contact.Role,
        };
        if (!string.IsNullOrWhiteSpace(contact.Id))
            body["id"] = contact.Id.Trim();
        var saved = await PostAsync($"api/Sales/ClientContact?clientId={Uri.EscapeDataString(customerId)}", body, ct).ConfigureAwait(false);
        return saved.IsSuccess
            ? ReadCustomer(saved.Value!)
            : Result<SeedBooksCustomerCommand>.Failure(saved.Error!, saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    public async Task<Result<SeedBooksCustomerCommand>> LinkContactAsync(string customerId, LinkCateringContactCommand link, CancellationToken ct = default)
    {
        var body = new JsonObject { ["contactId"] = link.ContactId, ["role"] = link.Role };
        var saved = await PostAsync($"api/Sales/LinkClientContact?clientId={Uri.EscapeDataString(customerId)}", body, ct).ConfigureAwait(false);
        return saved.IsSuccess
            ? ReadCustomer(saved.Value!)
            : Result<SeedBooksCustomerCommand>.Failure(saved.Error!, saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    public async Task<Result<SeedBooksCustomerCommand>> RemoveContactAsync(string customerId, string contactId, CancellationToken ct = default)
    {
        var removed = await SendJsonAsync(HttpMethod.Delete,
            $"api/Sales/DeleteClientContact?clientId={Uri.EscapeDataString(customerId)}&contactId={Uri.EscapeDataString(contactId)}", null, ct).ConfigureAwait(false);
        if (!removed.IsSuccess)
            return Result<SeedBooksCustomerCommand>.Failure(removed.Error!, removed.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        return removed.Value is JsonObject client
            ? ReadCustomer(client)
            : Result<SeedBooksCustomerCommand>.Failure("Geek-Accounting answered a body that is not a client.", CateringFailureCodes.StoreUnavailable);
    }

    /// <summary>Geek-Accounting's Client answer: id, name, email, phone, billToContactId, and contacts with their own flags.</summary>
    private static Result<SeedBooksCustomerCommand> ReadCustomer(JsonObject client)
    {
        var id = Str(client["id"]);
        var name = Str(client["name"]);
        if (id is null || name is null)
            return Result<SeedBooksCustomerCommand>.Failure("Geek-Accounting saved the customer and answered no id.", CateringFailureCodes.StoreUnavailable);
        var billTo = Str(client["billToContactId"]);
        var contacts = new List<CateringCustomerContact>();
        if (client["contacts"] is JsonArray list)
        {
            foreach (var item in list.OfType<JsonObject>())
            {
                var contactId = Str(item["id"]);
                if (contactId is null) continue;
                var full = Str(item["fullName"]) ?? string.Join(' ', new[] { Str(item["firstName"]), Str(item["lastName"]) }.OfType<string>());
                contacts.Add(new CateringCustomerContact(
                    contactId,
                    string.IsNullOrWhiteSpace(full) ? name : full,
                    Str(item["email"]),
                    Str(item["phone"]),
                    item["isPrimary"] is JsonValue p && p.TryGetValue<bool>(out var primary) && primary,
                    (item["isBillTo"] is JsonValue b && b.TryGetValue<bool>(out var bill) && bill) || (billTo is not null && billTo == contactId),
                    Str(item["role"])));
            }
        }
        // A client answer lists every contact the client has.
        return Result<SeedBooksCustomerCommand>.Success(new SeedBooksCustomerCommand(id, name, Str(client["email"]), Str(client["phone"]), contacts, ContactsComplete: true));
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim()
        : node is JsonValue number && number.TryGetValue<long>(out var n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<Result<string>> SaveReceiptAsync(AccountGoReceiptDraft receipt, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["customerId"] = receipt.CustomerId,
            ["receiptDate"] = receipt.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["amount"] = receipt.Amount,
            ["referenceNo"] = Blank(receipt.ReferenceNo),
            ["memo"] = Blank(receipt.Memo),
        };
        var saved = await PostAsync("api/Sales/SaveReceipt", body, ct).ConfigureAwait(false);
        if (!saved.IsSuccess) return Result<string>.Failure(saved.Error!, saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        return Str(saved.Value!["id"]) is { } id
            ? Result<string>.Success(id)
            : Result<string>.Failure("Geek-Accounting saved the receipt and answered no id.", CateringFailureCodes.StoreUnavailable);
    }

    public async Task<Result<AccountGoAllocation>> ApplyReceiptAsync(string customerId, string receiptId, string invoiceId, DateOnly date, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["customerId"] = customerId,
            ["receiptId"] = receiptId,
            ["date"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["allocationLines"] = new JsonArray { new JsonObject { ["invoiceId"] = invoiceId, ["allocateAvailable"] = true } },
        };
        var saved = await PostAsync("api/Sales/SaveAllocation", body, ct).ConfigureAwait(false);
        if (!saved.IsSuccess) return Result<AccountGoAllocation>.Failure(saved.Error!, saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var applied = saved.Value!["allocations"] is JsonArray list
            ? list.OfType<JsonObject>().Sum(a => a["amount"] is JsonValue v && v.TryGetValue<decimal>(out var d) ? d : 0m)
            : 0m;
        var left = saved.Value["unallocated"] is JsonValue u && u.TryGetValue<decimal>(out var rest) ? rest : 0m;
        return Result<AccountGoAllocation>.Success(new AccountGoAllocation(applied, left));
    }

    public Task<Result<AccountGoInvoiceRef>> CreateDraftInvoiceAsync(AccountGoInvoiceDraft invoice, CancellationToken ct = default) =>
        SaveInvoiceAsync(null, invoice, ct);

    public Task<Result<AccountGoInvoiceRef>> ReplaceDraftInvoiceAsync(string invoiceId, AccountGoInvoiceDraft invoice, CancellationToken ct = default) =>
        SaveInvoiceAsync(invoiceId, invoice, ct);

    public async Task<Result<AccountGoGrantState>> GrantAsync(CancellationToken ct = default)
    {
        var read = await SendJsonAsync(HttpMethod.Get, "api/integrations/geek-cater/grant", null, ct).ConfigureAwait(false);
        if (!read.IsSuccess) return Result<AccountGoGrantState>.Failure(read.Error!, read.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        int Int(string name) => read.Value![name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 1;
        var can = read.Value!["canRunInvoiceLifecycle"] is JsonValue c && c.TryGetValue<bool>(out var b) && b;
        return Result<AccountGoGrantState>.Success(new AccountGoGrantState(Int("consentVersion"), Int("currentConsentVersion"), can));
    }

    public async Task<Result<AccountGoInvoiceState>> GetInvoiceAsync(string invoiceId, CancellationToken ct = default)
    {
        var read = await SendJsonAsync(HttpMethod.Get, $"api/Sales/SalesInvoice?id={Uri.EscapeDataString(invoiceId)}", null, ct).ConfigureAwait(false);
        if (!read.IsSuccess) return Result<AccountGoInvoiceState>.Failure(read.Error!, read.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var row = read.Value!;
        decimal Money(string name) => row[name] is JsonValue v && v.TryGetValue<decimal>(out var d) ? d : 0m;
        string? Text(string name) => row[name] is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;
        return Result<AccountGoInvoiceState>.Success(new AccountGoInvoiceState(
            invoiceId, Text("no"), Text("status") ?? "Draft", Money("totalAmountAfterTax"), Money("paidAmount"), Money("creditedAmount"), Money("balanceDue")));
    }

    public async Task<Result<AccountGoInvoiceRef>> IssueInvoiceAsync(string invoiceId, CancellationToken ct = default)
    {
        var issued = await PostAsync($"api/Sales/IssueSalesInvoice?id={Uri.EscapeDataString(invoiceId)}", new JsonObject(), ct).ConfigureAwait(false);
        if (!issued.IsSuccess) return Result<AccountGoInvoiceRef>.Failure(issued.Error!, issued.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var number = issued.Value!["no"] is JsonValue no && no.TryGetValue<string>(out var text) ? text : null;
        return Result<AccountGoInvoiceRef>.Success(new AccountGoInvoiceRef(invoiceId, number));
    }

    public async Task<Result<bool>> VoidInvoiceAsync(string invoiceId, DateOnly date, CancellationToken ct = default)
    {
        var voided = await PostAsync(
            $"api/Sales/VoidSalesInvoice?id={Uri.EscapeDataString(invoiceId)}&date={date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", new JsonObject(), ct)
            .ConfigureAwait(false);
        return voided.IsSuccess ? Result<bool>.Success(true) : Result<bool>.Failure(voided.Error!, voided.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    public async Task<Result<string>> PostCreditNoteAsync(AccountGoCreditDraft credit, decimal applyAmount, CancellationToken ct = default)
    {
        var lines = new JsonArray();
        foreach (var line in credit.Lines)
        {
            lines.Add(new JsonObject
            {
                ["taxId"] = line.TaxId,
                ["isShippingLine"] = false,
                ["description"] = line.Description,
                ["quantity"] = 1m,
                ["unitPrice"] = line.Amount,
                ["discountAmount"] = 0m,
            });
        }
        var draft = await PostAsync("api/sales/credits/drafts", new JsonObject
        {
            ["customerId"] = credit.CustomerId,
            ["sourceSalesInvoiceHeaderId"] = credit.SourceInvoiceId,
            ["date"] = credit.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["kind"] = 1, // PriceOrServiceAdjustment
            ["returnGoodsWithoutRestock"] = false,
            ["reason"] = credit.Reason,
            ["sourceReference"] = credit.Reason,
            ["lines"] = lines,
        }, ct).ConfigureAwait(false);
        if (!draft.IsSuccess) return Result<string>.Failure(draft.Error!, draft.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var id = draft.Value!["id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id)) return Result<string>.Failure("Geek-Accounting saved the credit note and answered no id.", CateringFailureCodes.StoreUnavailable);
        var posted = await PostAsync($"api/sales/credits/{Uri.EscapeDataString(id)}/post", new JsonObject
        {
            ["applyToSourceInvoiceAmount"] = applyAmount,
            ["submitAndPost"] = true,
        }, ct).ConfigureAwait(false);
        return posted.IsSuccess ? Result<string>.Success(id) : Result<string>.Failure(posted.Error!, posted.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    private async Task<Result<AccountGoInvoiceRef>> SaveInvoiceAsync(string? invoiceId, AccountGoInvoiceDraft invoice, CancellationToken ct)
    {
        var lines = new JsonArray();
        foreach (var line in invoice.Lines)
        {
            lines.Add(new JsonObject
            {
                ["itemDescription"] = line.Description,
                ["quantity"] = line.Quantity,
                ["amount"] = line.UnitAmount,
                ["discount"] = line.DiscountPercent,
                ["taxId"] = line.TaxId,
                ["isGratuity"] = line.IsGratuity,
            });
        }
        var body = new JsonObject
        {
            ["customerId"] = invoice.CustomerId,
            ["invoiceDate"] = invoice.InvoiceDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            // Sprint 4.2: new lines take the tax in force on the event's date, as catering resolved them.
            ["taxPointDate"] = invoice.TaxPointDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["referenceNo"] = invoice.ReferenceNo,
            ["notes"] = invoice.Notes,
            ["status"] = "Draft",
            ["salesInvoiceLines"] = lines,
        };
        // Sprint 4.7: an id replaces that draft's lines (the lines it had and these do not name go).
        if (invoiceId is not null) body["id"] = invoiceId;
        var saved = await PostAsync("api/Sales/SaveSalesInvoice", body, ct).ConfigureAwait(false);
        if (!saved.IsSuccess)
            return Result<AccountGoInvoiceRef>.Failure(saved.Error!, saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var id = saved.Value!["id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id))
            return Result<AccountGoInvoiceRef>.Failure("Geek-Accounting saved the invoice and answered no id.", CateringFailureCodes.StoreUnavailable);
        var number = saved.Value["no"] is JsonValue no && no.TryGetValue<string>(out var text) ? text : null;
        return Result<AccountGoInvoiceRef>.Success(new AccountGoInvoiceRef(id, number));
    }

    private async Task<Result<JsonObject>> PostAsync(string path, JsonObject body, CancellationToken ct)
    {
        var sent = await SendJsonAsync(HttpMethod.Post, path, body, ct).ConfigureAwait(false);
        if (!sent.IsSuccess) return Result<JsonObject>.Failure(sent.Error!, sent.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        return sent.Value is JsonObject parsed
            ? Result<JsonObject>.Success(parsed)
            : Result<JsonObject>.Failure("Geek-Accounting answered a body that is not an object.", CateringFailureCodes.StoreUnavailable);
    }

    private async Task<Result<JsonNode>> SendJsonAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        if (!settings.IsConfigured)
            return Result<JsonNode>.Failure("Geek-Accounting is not set up on GeekAPI (GEEK_ACCOUNTING_URL).", CateringFailureCodes.StoreUnavailable);
        if (active.BusinessId is not { } businessId)
            return Result<JsonNode>.Failure("No business is active.", CateringFailureCodes.InvalidRequest);
        var business = await businesses.GetAsync(businessId, ct).ConfigureAwait(false);
        if (!business.IsSuccess)
            return Result<JsonNode>.Failure(business.Error ?? "The business could not be read.", business.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        if (business.Value!.Accounting is not { } link)
            return Result<JsonNode>.Failure("Connect this business to Geek-Accounting in Settings first.", CateringFailureCodes.InvalidRequest);
        try
        {
            var token = await tokens.GetAsync(renew: false, ct).ConfigureAwait(false);
            var (status, text) = await SendAsync(method, path, body, token, link.OrgSlug, businessId, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.Unauthorized)
            {
                token = await tokens.GetAsync(renew: true, ct).ConfigureAwait(false);
                (status, text) = await SendAsync(method, path, body, token, link.OrgSlug, businessId, ct).ConfigureAwait(false);
            }
            if (status == HttpStatusCode.Forbidden)
                return Result<JsonNode>.Failure(
                    $"Geek-Accounting no longer lets this business reach the {link.OrgName} workspace. Connect it again in Settings.",
                    CateringFailureCodes.InvalidRequest);
            if ((int)status is < 200 or > 299)
            {
                var code = status == HttpStatusCode.BadRequest ? CateringFailureCodes.InvalidRequest : CateringFailureCodes.StoreUnavailable;
                if (code == CateringFailureCodes.StoreUnavailable)
                    logger.LogError("Geek-Accounting answered {Status} for {Method} {Path}.", (int)status, method, path);
                return Result<JsonNode>.Failure($"Geek-Accounting refused the request ({(int)status}): {Trim(text)}", code);
            }
            return JsonNode.Parse(text) is { } parsed
                ? Result<JsonNode>.Success(parsed)
                : Result<JsonNode>.Failure("Geek-Accounting answered an empty body.", CateringFailureCodes.StoreUnavailable);
        }
        catch (AccountGoSessionException ex)
        {
            return Result<JsonNode>.Failure(ex.Message, CateringFailureCodes.StoreUnavailable);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Geek-Accounting unreachable for {Method} {Path}.", method, path);
            return Result<JsonNode>.Failure("Geek-Accounting is unreachable.", CateringFailureCodes.StoreUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogError("Geek-Accounting timed out for {Method} {Path}.", method, path);
            return Result<JsonNode>.Failure("Geek-Accounting timed out.", CateringFailureCodes.StoreUnavailable);
        }
        catch (JsonException)
        {
            return Result<JsonNode>.Failure("Geek-Accounting answered a body that did not parse.", CateringFailureCodes.StoreUnavailable);
        }
    }

    private async Task<(HttpStatusCode Status, string Text)> SendAsync(
        HttpMethod method, string path, JsonObject? body, string token, string orgSlug, Guid businessId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(settings.ApiUrl!, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add(OrgHeader, orgSlug);
        request.Headers.Add(BusinessHeader, businessId.ToString("D"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(JsonOpts), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    private static string Trim(string text)
    {
        var value = string.IsNullOrWhiteSpace(text) ? "no detail" : text.Trim();
        return value.Length > 300 ? value[..300] : value;
    }
}

public sealed class AccountGoSessionException(string message) : Exception(message);
