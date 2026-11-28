using System.Net;
using System.Net.Http.Json;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>Content Studio source-library calls to GeekRepository. Tenant identity remains server-to-server only.</summary>
public sealed class HttpContentSourceRepository(HttpClient http) : IContentSourceStore
{
    public async Task<Result<ContentSource>> CreateAsync(Guid tenantId, CreateContentSourceCommand command, CancellationToken ct = default)
    {
        using var request = Request(HttpMethod.Post, "repo/social/content/sources", tenantId);
        request.Content = JsonContent.Create(command);
        return await SendAsync<ContentSource>(request, ct).ConfigureAwait(false);
    }

    public async Task<Result<ContentSource>> GetAsync(Guid tenantId, Guid sourceId, CancellationToken ct = default)
    {
        using var request = Request(HttpMethod.Get, $"repo/social/content/sources/{sourceId}", tenantId);
        return await SendAsync<ContentSource>(request, ct).ConfigureAwait(false);
    }

    public async Task<Result<IReadOnlyList<ContentSource>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default)
    {
        using var request = Request(HttpMethod.Get, $"repo/social/content/sources?limit={limit}", tenantId);
        var result = await SendAsync<List<ContentSource>>(request, ct).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<IReadOnlyList<ContentSource>>.Success(result.Value!)
            : Result<IReadOnlyList<ContentSource>>.Failure(result.Error ?? "The source list failed.", result.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, Guid tenantId)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(HttpSocialRepository.TenantHeader, tenantId.ToString());
        return request;
    }

    private async Task<Result<T>> SendAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false);
                return value is null ? Result<T>.Failure("GeekRepository returned no content.", SocialFailureCodes.StoreUnavailable) : Result<T>.Success(value);
            }
            var message = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.NotFound => Result<T>.Failure(message, SocialFailureCodes.NotFound),
                HttpStatusCode.BadRequest => Result<T>.Failure(message, SocialFailureCodes.InvalidRequest),
                HttpStatusCode.Conflict => Result<T>.Failure(message, SocialFailureCodes.Conflict),
                _ => Result<T>.Failure("GeekRepository is unavailable.", SocialFailureCodes.StoreUnavailable),
            };
        }
        catch (HttpRequestException) { return Result<T>.Failure("GeekRepository is unreachable.", SocialFailureCodes.StoreUnavailable); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return Result<T>.Failure("GeekRepository timed out.", SocialFailureCodes.StoreUnavailable); }
    }
}
