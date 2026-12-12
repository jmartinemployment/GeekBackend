using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>A connect request Geek-Accounting opened (P2.1): the page the admin approves it on, and when it expires.</summary>
public sealed record AccountGoConnectRequest(string RequestId, string ApproveUrl, DateTimeOffset ExpiresAt);

/// <summary>Where a connect request stands. Workspace is set once it is approved.</summary>
public sealed record AccountGoConnectStatus(string RequestId, Guid BusinessId, string Status, AccountGoWorkspace? Workspace);

public sealed record AccountGoWorkspace(string CompanyId, string Slug, string Name);

/// <summary>
/// The consent handshake with Geek-Accounting (P2.1), as the geek-cater machine client. GeekAPI opens a short-lived, single-use
/// request naming the business and the admin's GeekOAuth subject; the admin approves it in Geek-Accounting after signing in through
/// GeekOAuth as that same person, choosing a workspace they own or administer; GeekAPI then reads the outcome back from
/// Geek-Accounting itself, never from the browser. Disconnecting revokes the grant there.
/// </summary>
public sealed class HttpAccountGoConnections(HttpClient http, AccountGoSettings settings, AccountGoMachineToken tokens, ILogger<HttpAccountGoConnections> logger)
{
    private const string Base = "api/integrations/geek-cater/";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public bool IsConfigured => settings.IsConfigured;

    public async Task<Result<AccountGoConnectRequest>> OpenAsync(Guid businessId, string businessName, string adminSub, string redirectUrl, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["businessId"] = businessId.ToString("D"),
            ["businessName"] = businessName,
            ["adminSub"] = adminSub,
            ["redirectUrl"] = redirectUrl,
        };
        var sent = await SendAsync(HttpMethod.Post, Base + "connect-requests", body, null, ct);
        if (!sent.IsSuccess) return Result<AccountGoConnectRequest>.Failure(sent.Error!, sent.ErrorCode!);
        var json = sent.Value!;
        var id = json["requestId"]?.GetValue<string>();
        var approve = json["approveUrl"]?.GetValue<string>();
        var expires = json["expiresAt"]?.GetValue<DateTimeOffset>();
        return id is null || approve is null || expires is null
            ? Result<AccountGoConnectRequest>.Failure("Geek-Accounting answered an incomplete connect request.", CateringFailureCodes.StoreUnavailable)
            : Result<AccountGoConnectRequest>.Success(new AccountGoConnectRequest(id, approve, expires.Value));
    }

    public async Task<Result<AccountGoConnectStatus>> StatusAsync(string requestId, CancellationToken ct)
    {
        var sent = await SendAsync(HttpMethod.Get, Base + "connect-requests/" + Uri.EscapeDataString(requestId), null, null, ct);
        if (!sent.IsSuccess) return Result<AccountGoConnectStatus>.Failure(sent.Error!, sent.ErrorCode!);
        var json = sent.Value!;
        if (!Guid.TryParse(json["businessId"]?.GetValue<string>(), out var businessId) || json["status"]?.GetValue<string>() is not { } status)
            return Result<AccountGoConnectStatus>.Failure("Geek-Accounting answered an incomplete connect request.", CateringFailureCodes.StoreUnavailable);
        AccountGoWorkspace? workspace = null;
        if (json["workspace"] is JsonObject w
            && w["companyId"]?.GetValue<string>() is { } company && w["slug"]?.GetValue<string>() is { } slug && w["name"]?.GetValue<string>() is { } name)
            workspace = new AccountGoWorkspace(company, slug, name);
        return Result<AccountGoConnectStatus>.Success(new AccountGoConnectStatus(requestId, businessId, status, workspace));
    }

    /// <summary>
    /// Subscribes the business's endpoint to its granted workspace's events (P2.2). Geek-Accounting answers the subscription and its
    /// signing secret (whsec_...) once; subscribing again replaces both.
    /// </summary>
    public async Task<Result<(string SubscriptionId, string Secret)>> SubscribeAsync(Guid businessId, string orgSlug, string endpointUrl, CancellationToken ct)
    {
        var sent = await SendAsync(HttpMethod.Post, Base + "subscription", new JsonObject { ["endpointUrl"] = endpointUrl }, (orgSlug, businessId), ct);
        if (!sent.IsSuccess) return Result<(string, string)>.Failure(sent.Error!, sent.ErrorCode!);
        var id = sent.Value!["subscriptionId"]?.GetValue<string>();
        var secret = sent.Value["secret"]?.GetValue<string>();
        return id is null || secret is null || !secret.StartsWith("whsec_", StringComparison.Ordinal)
            ? Result<(string, string)>.Failure("Geek-Accounting answered an incomplete subscription.", CateringFailureCodes.StoreUnavailable)
            : Result<(string, string)>.Success((id, secret));
    }

    public async Task<Result<bool>> RevokeAsync(Guid businessId, string orgSlug, CancellationToken ct)
    {
        var sent = await SendAsync(HttpMethod.Delete, Base + "grant", null, (orgSlug, businessId), ct, allowNotFound: true);
        return sent.IsSuccess ? Result<bool>.Success(true) : Result<bool>.Failure(sent.Error!, sent.ErrorCode!);
    }

    private async Task<Result<JsonObject>> SendAsync(
        HttpMethod method, string path, JsonObject? body, (string Org, Guid Business)? scope, CancellationToken ct, bool allowNotFound = false)
    {
        if (!settings.IsConfigured)
            return Result<JsonObject>.Failure("Geek-Accounting is not set up on GeekAPI (GEEK_ACCOUNTING_URL).", CateringFailureCodes.StoreUnavailable);
        try
        {
            var (status, text) = await OnceAsync(method, path, body, scope, await tokens.GetAsync(false, ct), ct);
            if (status == HttpStatusCode.Unauthorized)
                (status, text) = await OnceAsync(method, path, body, scope, await tokens.GetAsync(true, ct), ct);
            if (status == HttpStatusCode.NotFound && allowNotFound) return Result<JsonObject>.Success([]);
            if (status == HttpStatusCode.NotFound)
                return Result<JsonObject>.Failure("Geek-Accounting does not know that connect request.", CateringFailureCodes.NotFound);
            if ((int)status is < 200 or > 299)
            {
                var code = (int)status is >= 400 and < 500 ? CateringFailureCodes.InvalidRequest : CateringFailureCodes.StoreUnavailable;
                if (code == CateringFailureCodes.StoreUnavailable) logger.LogError("Geek-Accounting answered {Status} for {Method} {Path}.", (int)status, method, path);
                return Result<JsonObject>.Failure($"Geek-Accounting refused the connection ({(int)status}): {Trim(text)}", code);
            }
            return string.IsNullOrWhiteSpace(text)
                ? Result<JsonObject>.Success([])
                : JsonNode.Parse(text) is JsonObject parsed
                    ? Result<JsonObject>.Success(parsed)
                    : Result<JsonObject>.Failure("Geek-Accounting answered a body that is not an object.", CateringFailureCodes.StoreUnavailable);
        }
        catch (AccountGoSessionException ex)
        {
            return Result<JsonObject>.Failure(ex.Message, CateringFailureCodes.StoreUnavailable);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Geek-Accounting unreachable for {Method} {Path}.", method, path);
            return Result<JsonObject>.Failure("Geek-Accounting is unreachable.", CateringFailureCodes.StoreUnavailable);
        }
        catch (JsonException)
        {
            return Result<JsonObject>.Failure("Geek-Accounting answered a body that did not parse.", CateringFailureCodes.StoreUnavailable);
        }
    }

    private async Task<(HttpStatusCode, string)> OnceAsync(
        HttpMethod method, string path, JsonObject? body, (string Org, Guid Business)? scope, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(settings.ApiUrl!, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (scope is { } s)
        {
            request.Headers.Add(HttpAccountGoBooks.OrgHeader, s.Org);
            request.Headers.Add(HttpAccountGoBooks.BusinessHeader, s.Business.ToString("D"));
        }
        if (body is not null) request.Content = new StringContent(body.ToJsonString(JsonOpts), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static string Trim(string text)
    {
        var value = string.IsNullOrWhiteSpace(text) ? "no detail" : text.Trim();
        return value.Length > 300 ? value[..300] : value;
    }
}
