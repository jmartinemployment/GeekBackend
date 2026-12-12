using System.Net.Http.Json;

namespace GeekAPI.HttpClients;

/// <summary>Records a Geek-Cater membership in GeekOAuth, which owns memberships and issues them as catering_membership claims.</summary>
public interface IGeekOAuthCateringMemberships
{
    /// <summary>Idempotent. False when GeekOAuth refused or could not be reached; the reason is logged.</summary>
    Task<bool> GrantAsync(Guid businessId, string userId, IReadOnlyList<string> scopes, CancellationToken ct);
}

/// <summary>
/// PUT api/internal/catering/businesses/{businessId}/members/{userId} on GeekOAuth, as the geekapi machine client with internal.api
/// (GeekOAuthTokenHandler attaches the client-credentials token).
/// </summary>
public sealed class HttpGeekOAuthCateringMemberships(HttpClient http, ILogger<HttpGeekOAuthCateringMemberships> logger) : IGeekOAuthCateringMemberships
{
    public async Task<bool> GrantAsync(Guid businessId, string userId, IReadOnlyList<string> scopes, CancellationToken ct)
    {
        var path = $"api/internal/catering/businesses/{businessId:D}/members/{Uri.EscapeDataString(userId)}";
        try
        {
            using var response = await http.PutAsJsonAsync(path, new { scopes }, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return true;
            logger.LogError("GeekOAuth answered {Status} recording a Geek-Cater membership for business {BusinessId}.", (int)response.StatusCode, businessId);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "GeekOAuth unreachable recording a Geek-Cater membership for business {BusinessId}.", businessId);
            return false;
        }
    }
}
