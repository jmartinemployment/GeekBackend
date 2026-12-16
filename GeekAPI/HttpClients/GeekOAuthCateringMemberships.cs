using System.Net.Http.Json;

namespace GeekAPI.HttpClients;

/// <summary>Records a Geek-Cater membership in GeekOAuth, which owns memberships and issues them as catering_membership claims.</summary>
public interface IGeekOAuthCateringMemberships
{
    /// <summary>Idempotent. False when GeekOAuth refused or could not be reached; the reason is logged.</summary>
    Task<bool> GrantAsync(Guid businessId, string userId, IReadOnlyList<string> scopes, CancellationToken ct);

    /// <summary>Adds catering.client, keeping any staff roles. False when GeekOAuth refused or could not be reached.</summary>
    Task<bool> GrantClientAsync(Guid businessId, string userId, CancellationToken ct);

    /// <summary>Takes catering.client away, keeping any staff roles. False when GeekOAuth refused or could not be reached.</summary>
    Task<bool> RevokeClientAsync(Guid businessId, string userId, CancellationToken ct);

    /// <summary>Creates a single-use 7-day staff invitation in GeekOAuth and returns its raw token (null on failure).</summary>
    Task<string?> InviteStaffAsync(Guid businessId, string email, IReadOnlyList<string> scopes, string? invitedByUserId, CancellationToken ct) =>
        Task.FromResult<string?>(null);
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

    public Task<bool> GrantClientAsync(Guid businessId, string userId, CancellationToken ct) =>
        ClientAsync(HttpMethod.Put, businessId, userId, "granting", ct);

    public Task<bool> RevokeClientAsync(Guid businessId, string userId, CancellationToken ct) =>
        ClientAsync(HttpMethod.Delete, businessId, userId, "removing", ct);

    private sealed record CreatedInviteDto(string? Token);

    public async Task<string?> InviteStaffAsync(Guid businessId, string email, IReadOnlyList<string> scopes, string? invitedByUserId, CancellationToken ct)
    {
        var path = $"api/internal/catering/businesses/{businessId:D}/invitations";
        try
        {
            using var response = await http.PostAsJsonAsync(path, new { email, scopes, invitedByUserId }, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("GeekOAuth answered {Status} inviting staff for business {BusinessId}.", (int)response.StatusCode, businessId);
                return null;
            }
            var dto = await response.Content.ReadFromJsonAsync<CreatedInviteDto>(cancellationToken: ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(dto?.Token) ? null : dto.Token;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "GeekOAuth unreachable inviting staff for business {BusinessId}.", businessId);
            return null;
        }
    }

    private async Task<bool> ClientAsync(HttpMethod method, Guid businessId, string userId, string doing, CancellationToken ct)
    {
        var path = $"api/internal/catering/businesses/{businessId:D}/members/{Uri.EscapeDataString(userId)}/client";
        try
        {
            using var request = new HttpRequestMessage(method, path);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return true;
            logger.LogError("GeekOAuth answered {Status} {Doing} the Geek-Cater client role for business {BusinessId}.", (int)response.StatusCode, doing, businessId);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "GeekOAuth unreachable {Doing} the Geek-Cater client role for business {BusinessId}.", doing, businessId);
            return false;
        }
    }
}
