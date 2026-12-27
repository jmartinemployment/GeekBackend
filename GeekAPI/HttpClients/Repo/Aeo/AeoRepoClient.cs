using System.Net;
using System.Net.Http.Json;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;

namespace GeekAPI.HttpClients.Repo.Aeo;

/// <summary>
/// HTTP client implementation of <see cref="IAeoRepository"/> that forwards all AEO persistence
/// calls to <c>GeekRepository</c>'s <c>repo/aeo/*</c> endpoints using the ES256-signed <c>GeekRepository</c> client.
/// </summary>
public sealed class AeoRepoClient(IHttpClientFactory httpClientFactory) : IAeoRepository
{
    private HttpClient CreateClient() => httpClientFactory.CreateClient("GeekRepository");

    // ----- Sites -----

    public async Task<IReadOnlyList<AeoSite>> ListSitesAsync(string ownerUserId, CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync(
            $"repo/aeo/sites?ownerUserId={Uri.EscapeDataString(ownerUserId)}", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoSite>>(ct) ?? [];
    }

    public async Task<IReadOnlyList<AeoSite>> ListWeeklyScheduledSitesAsync(CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync("repo/aeo/sites/scheduled", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoSite>>(ct) ?? [];
    }

    public async Task<AeoSite?> GetSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync(
            $"repo/aeo/sites/{siteId:D}?ownerUserId={Uri.EscapeDataString(ownerUserId)}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<AeoSite>(ct);
    }

    public async Task<AeoSite> CreateSiteAsync(AeoSite site, CancellationToken ct = default)
    {
        using var response = await CreateClient().PostAsJsonAsync("repo/aeo/sites", site, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<AeoSite>(ct))!;
    }

    public async Task<AeoSite?> UpdateSiteAsync(AeoSite site, CancellationToken ct = default)
    {
        using var response = await CreateClient().PutAsJsonAsync($"repo/aeo/sites/{site.Id:D}", site, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<AeoSite>(ct);
    }

    public async Task<bool> DeleteSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default)
    {
        using var response = await CreateClient().DeleteAsync(
            $"repo/aeo/sites/{siteId:D}?ownerUserId={Uri.EscapeDataString(ownerUserId)}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        await EnsureSuccessAsync(response, ct);
        return true;
    }

    // ----- Prompts -----

    public async Task<IReadOnlyList<AeoPrompt>> ListPromptsAsync(Guid siteId, bool activeOnly = false, CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync(
            $"repo/aeo/sites/{siteId:D}/prompts?activeOnly={activeOnly.ToString().ToLowerInvariant()}", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoPrompt>>(ct) ?? [];
    }

    public async Task<AeoPrompt?> GetPromptAsync(Guid promptId, CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync($"repo/aeo/prompts/{promptId:D}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<AeoPrompt>(ct);
    }

    public async Task<AeoPrompt> CreatePromptAsync(AeoPrompt prompt, CancellationToken ct = default)
    {
        using var response = await CreateClient().PostAsJsonAsync("repo/aeo/prompts", prompt, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<AeoPrompt>(ct))!;
    }

    public async Task<IReadOnlyList<AeoPrompt>> UpsertPromptsAsync(Guid siteId, IReadOnlyList<AeoPrompt> prompts, CancellationToken ct = default)
    {
        using var response = await CreateClient().PutAsJsonAsync($"repo/aeo/sites/{siteId:D}/prompts/upsert", prompts, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoPrompt>>(ct) ?? [];
    }

    public async Task<AeoPrompt?> UpdatePromptAsync(AeoPrompt prompt, CancellationToken ct = default)
    {
        using var response = await CreateClient().PutAsJsonAsync(
            $"repo/aeo/sites/{prompt.SiteId:D}/prompts/{prompt.Id:D}", prompt, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<AeoPrompt>(ct);
    }

    public async Task<bool> DeletePromptAsync(Guid promptId, Guid siteId, CancellationToken ct = default)
    {
        using var response = await CreateClient().DeleteAsync(
            $"repo/aeo/sites/{siteId:D}/prompts/{promptId:D}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        await EnsureSuccessAsync(response, ct);
        return true;
    }

    // ----- Sweep runs -----

    public async Task<AeoSweepRun> CreateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default)
    {
        using var response = await CreateClient().PostAsJsonAsync("repo/aeo/sweeps", run, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<AeoSweepRun>(ct))!;
    }

    public async Task<AeoSweepRun?> GetSweepRunAsync(Guid runId, CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync($"repo/aeo/sweeps/{runId:D}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<AeoSweepRun>(ct);
    }

    public async Task<IReadOnlyList<AeoSweepRun>> ListSweepRunsAsync(Guid siteId, int limit = 20, CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync($"repo/aeo/sites/{siteId:D}/sweeps?limit={limit}", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoSweepRun>>(ct) ?? [];
    }

    public async Task UpdateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default)
    {
        using var response = await CreateClient().PutAsJsonAsync($"repo/aeo/sweeps/{run.Id:D}", run, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task<int> FailStaleRunningSweepsAsync(string errorMessage, CancellationToken ct = default)
    {
        using var response = await CreateClient().PostAsJsonAsync(
            "repo/aeo/sweeps/fail-stale",
            new { errorMessage },
            ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<int>(ct);
    }

    // ----- Sweep results & score summaries -----

    public async Task<AeoSweepResult> InsertSweepResultAsync(AeoSweepResult result, CancellationToken ct = default)
    {
        using var response = await CreateClient().PostAsJsonAsync("repo/aeo/sweep-results", result, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<AeoSweepResult>(ct))!;
    }

    public async Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsByRunAsync(Guid runId, CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync($"repo/aeo/sweeps/{runId:D}/results", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoSweepResult>>(ct) ?? [];
    }

    public async Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsBySiteAsync(
        Guid siteId,
        string? conditionsHash = null,
        int limit = 500,
        CancellationToken ct = default)
    {
        var qs = $"limit={limit}";
        if (!string.IsNullOrWhiteSpace(conditionsHash))
            qs += $"&conditionsHash={Uri.EscapeDataString(conditionsHash)}";

        using var response = await CreateClient().GetAsync($"repo/aeo/sites/{siteId:D}/results?{qs}", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoSweepResult>>(ct) ?? [];
    }

    public async Task<IReadOnlyList<AeoScoreSummary>> GetScoreSummariesAsync(
        Guid siteId,
        string? conditionsHash = null,
        CancellationToken ct = default)
    {
        var qs = string.IsNullOrWhiteSpace(conditionsHash)
            ? string.Empty
            : $"?conditionsHash={Uri.EscapeDataString(conditionsHash)}";

        using var response = await CreateClient().GetAsync($"repo/aeo/sites/{siteId:D}/scores{qs}", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoScoreSummary>>(ct) ?? [];
    }

    // ----- Audit snapshots -----

    public async Task<AeoAuditSnapshot> InsertAuditSnapshotAsync(AeoAuditSnapshot snapshot, CancellationToken ct = default)
    {
        using var response = await CreateClient().PostAsJsonAsync("repo/aeo/audits", snapshot, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<AeoAuditSnapshot>(ct))!;
    }

    public async Task<AeoAuditSnapshot?> GetLatestAuditSnapshotAsync(Guid siteId, CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync($"repo/aeo/sites/{siteId:D}/audits/latest", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<AeoAuditSnapshot>(ct);
    }

    public async Task<IReadOnlyList<AeoAuditSnapshot>> ListAuditSnapshotsAsync(Guid siteId, int limit = 20, CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync($"repo/aeo/sites/{siteId:D}/audits?limit={limit}", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoAuditSnapshot>>(ct) ?? [];
    }

    // ----- Gap actions -----

    public async Task<IReadOnlyList<AeoGapAction>> ListGapActionsAsync(Guid siteId, string? status = null, CancellationToken ct = default)
    {
        var qs = string.IsNullOrWhiteSpace(status)
            ? string.Empty
            : $"?status={Uri.EscapeDataString(status)}";

        using var response = await CreateClient().GetAsync($"repo/aeo/sites/{siteId:D}/gaps{qs}", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoGapAction>>(ct) ?? [];
    }

    public async Task<AeoGapAction> UpsertGapActionAsync(AeoGapAction action, CancellationToken ct = default)
    {
        using var response = await CreateClient().PostAsJsonAsync("repo/aeo/gaps", action, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<AeoGapAction>(ct))!;
    }

    public async Task<bool> UpdateGapActionStatusAsync(Guid actionId, Guid siteId, string status, CancellationToken ct = default)
    {
        using var response = await CreateClient().PatchAsJsonAsync(
            $"repo/aeo/sites/{siteId:D}/gaps/{actionId:D}/status",
            new { status },
            ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        await EnsureSuccessAsync(response, ct);
        return true;
    }

    // ----- Site change tags -----

    public async Task<IReadOnlyList<AeoChangeTag>> ListChangeTagsAsync(Guid siteId, int limit = 50, CancellationToken ct = default)
    {
        using var response = await CreateClient().GetAsync($"repo/aeo/sites/{siteId:D}/change-tags?limit={limit}", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<List<AeoChangeTag>>(ct) ?? [];
    }

    public async Task<AeoChangeTag> CreateChangeTagAsync(AeoChangeTag tag, CancellationToken ct = default)
    {
        using var response = await CreateClient().PostAsJsonAsync("repo/aeo/change-tags", tag, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<AeoChangeTag>(ct))!;
    }

    public async Task<bool> DeleteChangeTagAsync(Guid tagId, Guid siteId, CancellationToken ct = default)
    {
        using var response = await CreateClient().DeleteAsync(
            $"repo/aeo/sites/{siteId:D}/change-tags/{tagId:D}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        await EnsureSuccessAsync(response, ct);
        return true;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;

        var body = await response.Content.ReadAsStringAsync(ct);
        var snippet = body.Length > 500 ? body[..500] : body;
        throw new HttpRequestException(
            $"GeekRepository AEO call failed ({(int)response.StatusCode} {response.ReasonPhrase}): {snippet}",
            null,
            response.StatusCode);
    }
}
