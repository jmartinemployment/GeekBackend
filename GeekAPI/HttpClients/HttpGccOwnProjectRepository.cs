using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;

namespace GeekAPI.HttpClients;

/// <summary>The projects a person sees, from GeekRepository. Anything but an answer or a 404 throws.</summary>
public sealed class HttpGccOwnProjectRepository(HttpClient http) : IGccOwnProjectRepository
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default)
    {
        using var response = await http.GetAsync($"repo/content-creator/own-projects/{viewer.UserId:D}{GccViewerQuery.Operator(viewer, '?')}", ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<GccOwnProjectDto>>(Web, ct)
            ?? throw new JsonException("GeekRepository answered the list of projects with nothing.");
    }

    public async Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default)
    {
        using var response = await http.GetAsync(
            $"repo/content-creator/own-projects/{viewer.UserId:D}/{projectId:D}{GccViewerQuery.Operator(viewer, '?')}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<GccProjectDto>(Web, ct)
            ?? throw new JsonException("GeekRepository answered a project with nothing.");
    }
}

/// <summary>Whether a person sees one thing in Content Creator, from GeekRepository: 204 yes, 404 no, anything else throws.</summary>
public sealed class HttpGccTenancy(HttpClient http) : IGccTenancy
{
    public async Task<bool> SeesAsync(GccViewer viewer, GccHeld held, Guid id, CancellationToken ct = default)
    {
        using var response = await http.GetAsync(
            $"repo/content-creator/viewers/{viewer.UserId:D}/sees/{held}/{id:D}{GccViewerQuery.Operator(viewer, '?')}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        if (response.StatusCode == HttpStatusCode.NoContent) return true;
        response.EnsureSuccessStatusCode();
        throw new HttpRequestException(
            $"GeekRepository answered whether a person sees a {held} with {(int)response.StatusCode}, which is neither yes (204) nor no (404).");
    }
}

/// <summary>How a viewer travels to GeekRepository: the person, and the operator when one is set.</summary>
public static class GccViewerQuery
{
    /// <summary>"viewer=…" and, when an operator is set, "&amp;operator=…".</summary>
    public static string Of(GccViewer viewer) => $"viewer={viewer.UserId:D}{Operator(viewer, '&')}";

    /// <summary>The operator part alone, after <paramref name="separator"/>; empty when no operator is set.</summary>
    public static string Operator(GccViewer viewer, char separator) =>
        viewer.Operator is { } op ? $"{separator}operator={op:D}" : string.Empty;
}
