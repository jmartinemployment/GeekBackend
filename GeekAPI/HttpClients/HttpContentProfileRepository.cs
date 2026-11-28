using System.Net.Http.Json;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

public sealed class HttpContentProfileRepository(HttpClient http) : IContentProfileStore
{
    public Task<Result<ContentProfile>> GetProfileAsync(Guid tenantId, CancellationToken ct = default) => Send<ContentProfile>(HttpMethod.Get, "repo/social/content/profile", tenantId, null, ct);
    public Task<Result<ContentProfile>> SaveProfileAsync(Guid tenantId, SaveContentProfileCommand command, CancellationToken ct = default) => Send<ContentProfile>(HttpMethod.Put, "repo/social/content/profile", tenantId, command, ct);
    public Task<Result<ContentCallToAction>> CreateCtaAsync(Guid tenantId, CreateContentCallToActionCommand command, CancellationToken ct = default) => Send<ContentCallToAction>(HttpMethod.Post, "repo/social/content/ctas", tenantId, command, ct);
    public async Task<Result<IReadOnlyList<ContentCallToAction>>> ListCtasAsync(Guid tenantId, CancellationToken ct = default)
    {
        var result = await Send<List<ContentCallToAction>>(HttpMethod.Get, "repo/social/content/ctas", tenantId, null, ct);
        return result.IsSuccess ? Result<IReadOnlyList<ContentCallToAction>>.Success(result.Value!) : Result<IReadOnlyList<ContentCallToAction>>.Failure(result.Error!, result.ErrorCode!);
    }
    private async Task<Result<T>> Send<T>(HttpMethod method, string path, Guid tenantId, object? body, CancellationToken ct)
    {
        try { using var request = new HttpRequestMessage(method, path); request.Headers.Add(HttpSocialRepository.TenantHeader, tenantId.ToString()); if (body is not null) request.Content = JsonContent.Create(body); using var response = await http.SendAsync(request, ct); var text = await response.Content.ReadAsStringAsync(ct); if (!response.IsSuccessStatusCode) return Result<T>.Failure(string.IsNullOrWhiteSpace(text) ? "GeekRepository is unavailable." : text, response.StatusCode == System.Net.HttpStatusCode.BadRequest ? SocialFailureCodes.InvalidRequest : response.StatusCode == System.Net.HttpStatusCode.Conflict ? SocialFailureCodes.Conflict : SocialFailureCodes.StoreUnavailable); var value = System.Text.Json.JsonSerializer.Deserialize<T>(text, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }); return value is null ? Result<T>.Failure("GeekRepository returned no content.", SocialFailureCodes.StoreUnavailable) : Result<T>.Success(value); }
        catch (HttpRequestException) { return Result<T>.Failure("GeekRepository is unreachable.", SocialFailureCodes.StoreUnavailable); }
    }
}
