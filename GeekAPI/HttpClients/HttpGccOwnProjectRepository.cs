using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;

namespace GeekAPI.HttpClients;

/// <summary>One person's own projects, from GeekRepository. Anything but an answer or a 404 throws.</summary>
public sealed class HttpGccOwnProjectRepository(HttpClient http) : IGccOwnProjectRepository
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(string userId, CancellationToken ct = default)
    {
        using var response = await http.GetAsync(PathOf(userId), ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<GccOwnProjectDto>>(Web, ct)
            ?? throw new JsonException("GeekRepository answered the list of projects with nothing.");
    }

    public async Task<GccProjectDto?> GetAsync(Guid projectId, string userId, CancellationToken ct = default)
    {
        using var response = await http.GetAsync($"{PathOf(userId)}/{projectId:D}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<GccProjectDto>(Web, ct)
            ?? throw new JsonException("GeekRepository answered a project with nothing.");
    }

    private static string PathOf(string userId) => $"repo/content-creator/own-projects/{Uri.EscapeDataString(userId)}";
}
