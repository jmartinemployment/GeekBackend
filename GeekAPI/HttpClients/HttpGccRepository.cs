using System.Text;
using System.Text.Json;
using GeekApplication.Models.ContentCreator;

namespace GeekAPI.HttpClients;

/// <summary>A client written (<see cref="Client"/>), refused for its name (<see cref="Refusal"/>, the words to show), or gone.</summary>
public sealed record GccClientWrite(GccClientDto? Client, string? Refusal, bool NotFound = false);

public class HttpGccRepository : IGccProjectReader, IGccPartnerExtractionBank
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly HttpClient _http;
    private readonly ILogger<HttpGccRepository> _logger;

    public HttpGccRepository(HttpClient http, ILogger<HttpGccRepository> logger)
    {
        _http = http;
        _logger = logger;
    }

    public Task<GccCreateDto?> GetCreateAsync(Guid id, CancellationToken ct = default) =>
        GetAsync<GccCreateDto>($"repo/content-creator/creates/{id}", ct);

    public Task<IReadOnlyList<GccCreateDto>> ListCreatesAsync(Guid? clientId, string? ownerUserId, CancellationToken ct = default)
    {
        var q = new List<string>();
        if (clientId is Guid cid && cid != Guid.Empty) q.Add($"clientId={cid}");
        if (!string.IsNullOrWhiteSpace(ownerUserId)) q.Add($"ownerUserId={Uri.EscapeDataString(ownerUserId)}");
        var path = "repo/content-creator/creates" + (q.Count > 0 ? "?" + string.Join("&", q) : "");
        return GetListAsync<GccCreateDto>(path, ct);
    }

    public Task<GccCreateDto> CreateCreateAsync(CreateGccCreateCommand command, CancellationToken ct = default) =>
        PostAsync<GccCreateDto>("repo/content-creator/creates", command, ct);

    /// <summary>
    /// Write a create's brief, research or topic. A 404 and a 409 are answers, not faults, so they
    /// are read from the response rather than thrown by <c>EnsureSuccessStatusCode</c> -- the same
    /// reason <see cref="LogTimeAsync"/> reads its conflict.
    /// </summary>
    public async Task<GccCreateUpdateResult> UpdateBriefResearchAsync(
        Guid id,
        UpdateGccCreateBriefResearchCommand command,
        CancellationToken ct = default)
    {
        var content = new StringContent(JsonSerializer.Serialize(command, JsonOpts), Encoding.UTF8, "application/json");
        var req = new HttpRequestMessage(HttpMethod.Patch, $"repo/content-creator/creates/{id}/brief-research")
        {
            Content = content,
        };
        var res = await _http.SendAsync(req, ct);

        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return GccCreateUpdateResult.Missing();
        if (res.StatusCode == System.Net.HttpStatusCode.Conflict) return GccCreateUpdateResult.Conflict();

        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadAsStringAsync(ct);
        var create = JsonSerializer.Deserialize<GccCreateDto>(json, JsonOpts)
            ?? throw new InvalidOperationException($"Empty response updating create {id}");
        return GccCreateUpdateResult.Updated(create);
    }

    /// <summary>
    /// Delete a create and everything beneath it. False when the repository had no such create,
    /// which is not an error to the caller: the goal state is "gone".
    /// </summary>
    public Task<bool> DeleteCreateAsync(Guid id, CancellationToken ct = default) =>
        DeleteAsync($"repo/content-creator/creates/{id}", ct);

    public Task<GccArtifactDto?> GetArtifactAsync(Guid id, CancellationToken ct = default) =>
        GetAsync<GccArtifactDto>($"repo/content-creator/artifacts/{id}", ct);

    public Task<IReadOnlyList<GccArtifactDto>> ListArtifactsAsync(Guid createId, CancellationToken ct = default) =>
        GetListAsync<GccArtifactDto>($"repo/content-creator/artifacts?createId={createId}", ct);

    public Task<GccVersionEvidenceDto?> GetVersionEvidenceAsync(Guid versionId, CancellationToken ct = default) =>
        GetAsync<GccVersionEvidenceDto>($"repo/content-creator/version-evidence/by-version/{versionId}", ct);

    /// <summary>
    /// Record what a version was made from. A 409 -- the version already has its row, or does not
    /// exist -- is an answer and is returned as one, the way <see cref="LogTimeAsync"/> reads its conflict.
    /// </summary>
    public async Task<GccVersionEvidenceResult> CreateVersionEvidenceAsync(
        CreateGccVersionEvidenceCommand command, CancellationToken ct = default)
    {
        var content = new StringContent(JsonSerializer.Serialize(command, JsonOpts), Encoding.UTF8, "application/json");
        var res = await _http.PostAsync("repo/content-creator/version-evidence", content, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.Conflict)
            return GccVersionEvidenceResult.Refused(await res.Content.ReadAsStringAsync(ct));

        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadAsStringAsync(ct);
        var evidence = JsonSerializer.Deserialize<GccVersionEvidenceDto>(json, JsonOpts)
            ?? throw new InvalidOperationException("Empty response recording version evidence.");
        return GccVersionEvidenceResult.Written(evidence);
    }

    /// <summary>Every draft on a project, newest first.</summary>
    public Task<IReadOnlyList<GccArtifactDto>> ListProjectArtifactsAsync(Guid projectId, CancellationToken ct = default) =>
        GetListAsync<GccArtifactDto>($"repo/content-creator/projects/{projectId}/artifacts", ct);

    public Task<GccArtifactDto> CreateArtifactAsync(CreateGccArtifactCommand command, CancellationToken ct = default) =>
        PostAsync<GccArtifactDto>("repo/content-creator/artifacts", command, ct);

    public Task<GccArtifactVersionDto?> GetVersionAsync(Guid id, CancellationToken ct = default) =>
        GetAsync<GccArtifactVersionDto>($"repo/content-creator/versions/{id}", ct);

    public Task<IReadOnlyList<GccArtifactVersionDto>> ListVersionsAsync(Guid artifactId, CancellationToken ct = default) =>
        GetListAsync<GccArtifactVersionDto>($"repo/content-creator/versions?artifactId={artifactId}", ct);

    public Task<GccArtifactVersionDto> CreateVersionAsync(CreateGccArtifactVersionCommand command, CancellationToken ct = default) =>
        PostAsync<GccArtifactVersionDto>("repo/content-creator/versions", command, ct);

    public Task<GccSiteAnalysisDto?> GetSiteAnalysisAsync(Guid id, CancellationToken ct = default) =>
        GetAsync<GccSiteAnalysisDto>($"repo/content-creator/site-analyses/{id}", ct);

    public Task<GccSiteAnalysisDto?> GetLatestSiteAnalysisByDomainAsync(string domain, CancellationToken ct = default) =>
        GetAsync<GccSiteAnalysisDto>($"repo/content-creator/site-analyses/by-domain/{Uri.EscapeDataString(domain)}", ct);

    public async Task<bool> HasReadySiteAnalysisAsync(CancellationToken ct = default)
    {
        var body = await GetAsync<SiteAnalysisReadyDto>("repo/content-creator/site-analyses/ready", ct);
        return body?.Ready == true;
    }

    private sealed record SiteAnalysisReadyDto(bool Ready);

    public Task<GccSiteAnalysisDto> CreateSiteAnalysisAsync(CreateGccSiteAnalysisCommand command, CancellationToken ct = default) =>
        PostAsync<GccSiteAnalysisDto>("repo/content-creator/site-analyses", command, ct);

    public Task<GccSiteAnalysisDto> UpdateSiteAnalysisAsync(
        Guid id,
        UpdateGccSiteAnalysisCommand command,
        CancellationToken ct = default) =>
        PatchAsync<GccSiteAnalysisDto>($"repo/content-creator/site-analyses/{id}", command, ct);

    public Task<IReadOnlyList<GccSiteFindingDto>> ListSiteFindingsAsync(Guid analysisId, CancellationToken ct = default) =>
        GetListAsync<GccSiteFindingDto>($"repo/content-creator/site-analyses/{analysisId}/findings", ct);

    public Task<IReadOnlyList<GccSiteFindingDto>> ReplaceSiteFindingsAsync(
        Guid analysisId,
        CreateGccSiteFindingsCommand command,
        CancellationToken ct = default) =>
        PutAsync<IReadOnlyList<GccSiteFindingDto>>(
            $"repo/content-creator/site-analyses/{analysisId}/findings",
            command,
            ct);

    public Task<GccClientDto?> GetClientByIdAsync(Guid id, CancellationToken ct = default) =>
        GetAsync<GccClientDto>($"repo/content-creator/clients/{id}", ct);

    /// <summary>The clients the viewer sees with this name: none, one, or more only when two writes raced.</summary>
    public Task<IReadOnlyList<GccClientDto>> NamedClientsAsync(string name, GccViewer viewer, CancellationToken ct = default) =>
        GetListAsync<GccClientDto>($"repo/content-creator/clients?name={Uri.EscapeDataString(name)}&{GccViewerQuery.Of(viewer)}", ct);

    /// <summary>A new client owned by the viewer, or GeekRepository's refusal when the viewer already sees one of that name.</summary>
    public Task<GccClientWrite> CreateClientAsync(CreateGccClientCommand command, GccViewer viewer, CancellationToken ct = default) =>
        ClientWriteAsync(HttpMethod.Post, $"repo/content-creator/clients?{GccViewerQuery.Of(viewer)}", command, ct);

    /// <summary>The clients the viewer sees, by name.</summary>
    public Task<IReadOnlyList<GccClientDto>> ListClientsAsync(GccViewer viewer, CancellationToken ct = default) =>
        GetListAsync<GccClientDto>($"repo/content-creator/clients/all?{GccViewerQuery.Of(viewer)}", ct);

    /// <summary>The client's new details, or the refusal when the new name is another client's the viewer sees.</summary>
    public Task<GccClientWrite> UpdateClientAsync(UpdateGccClientCommand command, GccViewer viewer, CancellationToken ct = default) =>
        ClientWriteAsync(HttpMethod.Put, $"repo/content-creator/clients/{command.Id}?{GccViewerQuery.Of(viewer)}", command, ct);

    /// <summary>A 404 and a 409 are answers; anything else that is not a success throws.</summary>
    private async Task<GccClientWrite> ClientWriteAsync(HttpMethod method, string path, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json"),
        };
        using var res = await _http.SendAsync(request, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return new GccClientWrite(null, null, NotFound: true);
        if (res.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            // GeekRepository's Conflict(string): plain text, or a JSON string when the response was negotiated as JSON.
            var said = (await res.Content.ReadAsStringAsync(ct)).Trim();
            var refusal = res.Content.Headers.ContentType?.MediaType == "application/json" && said.StartsWith('"')
                ? JsonSerializer.Deserialize<string>(said, JsonOpts)
                : said;
            if (string.IsNullOrWhiteSpace(refusal))
                throw new HttpRequestException($"{method} {path} answered 409 without saying why.");
            return new GccClientWrite(null, refusal);
        }

        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadAsStringAsync(ct);
        return new GccClientWrite(
            JsonSerializer.Deserialize<GccClientDto>(json, JsonOpts)
                ?? throw new InvalidOperationException($"Empty response from {path}"),
            null);
    }

    public Task<bool> DeleteClientAsync(Guid id, CancellationToken ct = default) =>
        DeleteAsync($"repo/content-creator/clients/{id}", ct);

    public Task<GccProjectDto?> GetProjectAsync(Guid id, CancellationToken ct = default) =>
        GetAsync<GccProjectDto>($"repo/content-creator/projects/{id}", ct);

    public Task<IReadOnlyList<GccProjectDto>> ListProjectsByClientAsync(Guid clientId, CancellationToken ct = default) =>
        GetListAsync<GccProjectDto>($"repo/content-creator/projects?clientId={clientId}", ct);

    public Task<IReadOnlyList<GccProjectLogEntryDto>> GetProjectLogAsync(Guid projectId, CancellationToken ct = default) =>
        GetListAsync<GccProjectLogEntryDto>($"repo/content-creator/projects/{projectId}/log", ct);

    /// <summary>
    /// Create a project, carrying a 409 back as a result rather than an exception.
    /// </summary>
    /// <remarks>
    /// The shared <c>PostAsync</c> calls <c>EnsureSuccessStatusCode</c>, which turns the one
    /// status this call has a considered answer for into a thrown exception. A conflicting
    /// idempotency key is a thing the caller must be told about precisely, so it is read from the
    /// response here instead.
    /// </remarks>
    public async Task<GccProjectCreateResult> CreateProjectAsync(
        CreateGccProjectCommand command,
        CancellationToken ct = default)
    {
        var content = new StringContent(
            JsonSerializer.Serialize(command, JsonOpts),
            Encoding.UTF8,
            "application/json");

        var res = await _http.PostAsync("repo/content-creator/projects", content, ct);

        if (res.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            _logger.LogWarning(
                "GeekRepository refused project create for client {ClientId}: idempotency key in use by another client.",
                command.ClientId);
            return GccProjectCreateResult.ConflictingClient();
        }

        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadAsStringAsync(ct);
        var project = JsonSerializer.Deserialize<GccProjectDto>(json, JsonOpts)
            ?? throw new InvalidOperationException("Empty response from repo/content-creator/projects");

        return GccProjectCreateResult.Created(project);
    }

    /// <summary>
    /// Update a project's profile. A 404 and a 409 are answers -- the project is gone, or it changed
    /// after it was read -- and are returned as such rather than thrown by EnsureSuccessStatusCode,
    /// which turned a missing project into a 500.
    /// </summary>
    public Task<GccProjectWriteResult> UpdateProjectAsync(UpdateGccProjectCommand command, CancellationToken ct = default) =>
        ProjectWriteAsync(HttpMethod.Put, $"repo/content-creator/projects/{command.Id}", command, ct);

    public Task<IReadOnlyList<GccTaskDto>> ListTasksAsync(Guid projectId, CancellationToken ct = default) =>
        GetListAsync<GccTaskDto>($"repo/content-creator/projects/{projectId}/tasks", ct);

    public Task<GccTaskDto> CreateTaskAsync(CreateGccTaskCommand command, CancellationToken ct = default) =>
        PostAsync<GccTaskDto>($"repo/content-creator/projects/{command.ProjectId}/tasks", command, ct);

    public Task<GccTaskDto> UpdateTaskAsync(Guid projectId, UpdateGccTaskCommand command, CancellationToken ct = default) =>
        PutAsync<GccTaskDto>($"repo/content-creator/projects/{projectId}/tasks/{command.Id}", command, ct);

    public Task<IReadOnlyList<GccTimeEntryDto>> ListTimeAsync(Guid projectId, CancellationToken ct = default) =>
        GetListAsync<GccTimeEntryDto>($"repo/content-creator/projects/{projectId}/time", ct);

    public async Task<GccProjectTimeTotals> TimeTotalsAsync(Guid projectId, CancellationToken ct = default) =>
        await GetAsync<GccProjectTimeTotals>($"repo/content-creator/projects/{projectId}/time/totals", ct)
        ?? new GccProjectTimeTotals(0, 0, []);

    /// <summary>
    /// Log time, carrying a refusal back as a reason rather than an exception.
    /// </summary>
    /// <remarks>
    /// "That client has no rate" is the whole point of leaving rate nullable, and the operator has
    /// to read it. EnsureSuccessStatusCode would turn it into a 500 with the reason buried.
    /// </remarks>
    public async Task<GccTimeEntryResult> LogTimeAsync(
        CreateGccTimeEntryCommand command,
        CancellationToken ct = default)
    {
        var content = new StringContent(
            JsonSerializer.Serialize(command, JsonOpts),
            Encoding.UTF8,
            "application/json");

        var res = await _http.PostAsync(
            $"repo/content-creator/projects/{command.ProjectId}/time", content, ct);

        if (res.StatusCode == System.Net.HttpStatusCode.Conflict)
            return GccTimeEntryResult.Refused(await res.Content.ReadAsStringAsync(ct));

        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadAsStringAsync(ct);
        var entry = JsonSerializer.Deserialize<GccTimeEntryDto>(json, JsonOpts)
            ?? throw new InvalidOperationException("Empty response logging time.");
        return GccTimeEntryResult.Logged(entry);
    }

    public Task<IReadOnlyList<GccDeliverableDto>> ListDeliverablesAsync(Guid projectId, CancellationToken ct = default) =>
        GetListAsync<GccDeliverableDto>($"repo/content-creator/projects/{projectId}/deliverables", ct);

    /// <summary>
    /// Record a deliverable, carrying a refusal back as a reason rather than an exception.
    /// </summary>
    /// <remarks>
    /// "That create belongs to a different client" is a sentence the operator must read, and
    /// EnsureSuccessStatusCode would turn it into a 500 with the reason buried in a body nobody
    /// looks at.
    /// </remarks>
    public async Task<GccDeliverableResult> CreateDeliverableAsync(
        CreateGccDeliverableCommand command,
        CancellationToken ct = default)
    {
        var content = new StringContent(
            JsonSerializer.Serialize(command, JsonOpts),
            Encoding.UTF8,
            "application/json");

        var res = await _http.PostAsync(
            $"repo/content-creator/projects/{command.ProjectId}/deliverables", content, ct);

        if (res.StatusCode == System.Net.HttpStatusCode.Conflict)
            return GccDeliverableResult.Refused(await res.Content.ReadAsStringAsync(ct));

        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadAsStringAsync(ct);
        var deliverable = JsonSerializer.Deserialize<GccDeliverableDto>(json, JsonOpts)
            ?? throw new InvalidOperationException("Empty response recording a deliverable.");
        return GccDeliverableResult.Created(deliverable);
    }

    public Task<GccDeliverableDto> ChangeDeliverableStatusAsync(
        Guid projectId,
        ChangeGccDeliverableStatusCommand command,
        CancellationToken ct = default) =>
        PutAsync<GccDeliverableDto>(
            $"repo/content-creator/projects/{projectId}/deliverables/{command.Id}/status",
            command,
            ct);

    /// <summary>Point the project at the crawl of its own site the index holds now.</summary>
    public Task<GccProjectWriteResult> SetProjectSiteRunAsync(
        SetGccProjectSiteRunCommand command, CancellationToken ct = default) =>
        ProjectWriteAsync(HttpMethod.Put, $"repo/content-creator/projects/{command.ProjectId}/site-run", command, ct);

    public Task<GccProjectWriteResult> ChangeProjectStatusAsync(
        ChangeGccProjectStatusCommand command,
        CancellationToken ct = default) =>
        ProjectWriteAsync(HttpMethod.Put, $"repo/content-creator/projects/{command.Id}/status", command, ct);

    /// <summary>
    /// Save the project's brief as one revision. Not found and stale are answers, like the other
    /// project writes: a 409 here is an editor holding an old read, not a fault.
    /// </summary>
    public async Task<GccProjectBriefSaveResult> SaveProjectBriefAsync(
        SaveGccProjectBriefCommand command,
        CancellationToken ct = default)
    {
        var path = $"repo/content-creator/projects/{command.ProjectId}/brief";
        var request = new HttpRequestMessage(HttpMethod.Patch, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(command, JsonOpts), Encoding.UTF8, "application/json"),
        };
        var res = await _http.SendAsync(request, ct);

        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return GccProjectBriefSaveResult.Missing();
        if (res.StatusCode == System.Net.HttpStatusCode.Conflict) return GccProjectBriefSaveResult.Conflict();
        res.EnsureSuccessStatusCode();

        var json = await res.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<GccProjectBriefSaveResult>(json, JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }

    /// <summary>
    /// Soft-delete a project. Not found when it does not exist or was already deleted -- not an error
    /// to the caller, since either way the goal state ("gone from every view") already holds.
    /// </summary>
    public Task<GccProjectWriteResult> DeleteProjectAsync(Guid id, string actorUserId, CancellationToken ct = default) =>
        ProjectWriteAsync(
            HttpMethod.Delete, $"repo/content-creator/projects/{id}?actorUserId={Uri.EscapeDataString(actorUserId)}", null, ct);

    private async Task<GccProjectWriteResult> ProjectWriteAsync(
        HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
        var res = await _http.SendAsync(request, ct);

        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return GccProjectWriteResult.Missing();
        if (res.StatusCode == System.Net.HttpStatusCode.Conflict) return GccProjectWriteResult.Conflict();
        res.EnsureSuccessStatusCode();
        if (res.StatusCode == System.Net.HttpStatusCode.NoContent) return GccProjectWriteResult.Written(null);

        var json = await res.Content.ReadAsStringAsync(ct);
        var project = JsonSerializer.Deserialize<GccProjectDto>(json, JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
        return GccProjectWriteResult.Written(project);
    }

    /// <summary>
    /// Delete one log entry, for real — not the project's soft delete above. False when it does not
    /// exist, which includes "already deleted".
    /// </summary>
    public Task<bool> DeleteProjectLogEntryAsync(
        Guid projectId,
        long logEntryId,
        string actorUserId,
        CancellationToken ct = default) =>
        DeleteAsync(
            $"repo/content-creator/projects/{projectId}/log/{logEntryId}?actorUserId={Uri.EscapeDataString(actorUserId)}",
            ct);

    public Task<GccBankedPartnerExtractionDto?> FindBankedAsync(
        string partnerHost, string pagesDigest, CancellationToken ct = default) =>
        GetAsync<GccBankedPartnerExtractionDto>(
            $"repo/content-creator/partner-extractions/{Uri.EscapeDataString(partnerHost)}/{Uri.EscapeDataString(pagesDigest)}",
            ct);

    public Task<GccBankedPartnerExtractionDto> BankAsync(
        BankGccPartnerExtractionCommand command, CancellationToken ct = default) =>
        PostAsync<GccBankedPartnerExtractionDto>("repo/content-creator/partner-extractions", command, ct);

    /// <summary>The brief backfill's dry-run report. A read; a failure to read it is a fault, not an empty report.</summary>
    public async Task<GccBriefBackfillReport> GetBriefBackfillReportAsync(CancellationToken ct = default)
    {
        const string path = "repo/content-creator/brief-backfill/report";
        var res = await _http.GetAsync(path, ct);
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<GccBriefBackfillReport>(await res.Content.ReadAsStringAsync(ct), JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }

    /// <summary>Copy one project's brief onto it from its one create. Null when the project does not exist.</summary>
    public async Task<GccBriefCopyResult?> CopyBriefOntoProjectAsync(Guid projectId, CancellationToken ct = default)
    {
        var path = $"repo/content-creator/brief-backfill/projects/{projectId}";
        var res = await _http.PostAsync(path, content: null, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<GccBriefCopyResult>(await res.Content.ReadAsStringAsync(ct), JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }

    /// <summary>
    /// The project's newest run, running or ended. Null when it has never run -- and only a 404 means
    /// that: any other failure read as "never run" would tell the page nothing is going while a run is.
    /// </summary>
    /// <summary>One run, by id. Null when it does not exist.</summary>
    public async Task<GccGenerateJobDto?> GetGenerateJobAsync(Guid jobId, CancellationToken ct = default)
    {
        var res = await _http.GetAsync($"repo/content-creator/generate-jobs/{jobId}", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<GccGenerateJobDto>(await res.Content.ReadAsStringAsync(ct), JsonOpts);
    }

    /// <summary>Append to a run's record. Null when the job does not exist.</summary>
    public async Task<IReadOnlyList<GccGenerateJobEventDto>?> AppendGenerateJobEventsAsync(
        Guid jobId, IReadOnlyList<GccGenerateJobEventWrite> events, CancellationToken ct = default)
    {
        var path = $"repo/content-creator/generate-jobs/{jobId}/events";
        var content = new StringContent(
            JsonSerializer.Serialize(new AppendGccGenerateJobEventsCommand(events), JsonOpts), Encoding.UTF8, "application/json");
        var res = await _http.PostAsync(path, content, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<IReadOnlyList<GccGenerateJobEventDto>>(await res.Content.ReadAsStringAsync(ct), JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }

    /// <summary>A run's record, in order. Null when the job does not exist.</summary>
    public async Task<IReadOnlyList<GccGenerateJobEventDto>?> ListGenerateJobEventsAsync(Guid jobId, CancellationToken ct = default)
    {
        var res = await _http.GetAsync($"repo/content-creator/generate-jobs/{jobId}/events", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<IReadOnlyList<GccGenerateJobEventDto>>(await res.Content.ReadAsStringAsync(ct), JsonOpts) ?? [];
    }

    public async Task<GccGenerateJobDto?> GetLatestGenerateJobAsync(Guid projectId, CancellationToken ct = default)
    {
        var res = await _http.GetAsync($"repo/content-creator/projects/{projectId}/generate-jobs/latest", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<GccGenerateJobDto>(await res.Content.ReadAsStringAsync(ct), JsonOpts);
    }

    /// <summary>
    /// Delete the project's pages of these types, with their content and the pages derived from them.
    /// What a Generate does before it writes anything. Null when the project does not exist.
    /// </summary>
    /// <param name="names">Null is every page of those types. A list is only the pages with one of
    /// these names; with nothing in it no page is deleted and the repository is not asked.</param>
    public async Task<GccPagesDeleteResult?> DeleteProjectPagesAsync(
        Guid projectId, IReadOnlyList<string> types, IReadOnlyList<string>? names = null, CancellationToken ct = default)
    {
        if (names is { Count: 0 }) return new GccPagesDeleteResult(false, 0, 0);

        var query = string.Join("&", types.Select(t => $"type={Uri.EscapeDataString(t.Trim())}")
            .Concat((names ?? []).Select(n => $"name={Uri.EscapeDataString(n.Trim())}")));
        var path = $"repo/content-creator/projects/{projectId}/pages?{query}";
        var res = await _http.DeleteAsync(path, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<GccPagesDeleteResult>(await res.Content.ReadAsStringAsync(ct), JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }

    /// <summary>
    /// Delete the pieces of these types written from one page of the project, with their content. What
    /// a Repurpose does before it writes anything. Null when the project has no such page.
    /// </summary>
    public async Task<GccPiecesDeleteResult?> DeletePagePiecesAsync(
        Guid projectId, Guid pageId, IReadOnlyList<string> types, CancellationToken ct = default)
    {
        var query = string.Join("&", types.Select(t => $"type={Uri.EscapeDataString(t.Trim())}"));
        var path = $"repo/content-creator/projects/{projectId}/pages/{pageId}/pieces?{query}";
        var res = await _http.DeleteAsync(path, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<GccPiecesDeleteResult>(await res.Content.ReadAsStringAsync(ct), JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }

    /// <summary>
    /// Delete every piece of these types on the project, with its content, under a page or under none.
    /// What a Generate that writes short pieces does before it writes anything. Null when the project
    /// does not exist.
    /// </summary>
    public async Task<GccProjectPiecesDeleteResult?> DeleteProjectPiecesAsync(
        Guid projectId, IReadOnlyList<string> types, CancellationToken ct = default)
    {
        var query = string.Join("&", types.Select(t => $"type={Uri.EscapeDataString(t.Trim())}"));
        var path = $"repo/content-creator/projects/{projectId}/pieces?{query}";
        var res = await _http.DeleteAsync(path, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<GccProjectPiecesDeleteResult>(await res.Content.ReadAsStringAsync(ct), JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }

    /// <summary>The newest Repurpose of one page of the project, or null when it has never been repurposed.</summary>
    public async Task<GccGenerateJobDto?> GetLatestRepurposeJobAsync(Guid projectId, Guid pageId, CancellationToken ct = default)
    {
        var res = await _http.GetAsync($"repo/content-creator/projects/{projectId}/pages/{pageId}/generate-jobs/latest", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<GccGenerateJobDto>(await res.Content.ReadAsStringAsync(ct), JsonOpts);
    }

    /// <summary>
    /// Save every piece of one Generate to the project's pages, in one write: the content of the page
    /// that exists is replaced, a new page is created where none does. Null when the project does not
    /// exist; a refusal is carried in the result and means nothing was written.
    /// </summary>
    public async Task<GccGeneratedPiecesSaveResult?> SaveGeneratedPiecesAsync(
        Guid projectId, SaveGccGeneratedPiecesCommand command, CancellationToken ct = default)
    {
        var path = $"repo/content-creator/projects/{projectId}/generated";
        var content = new StringContent(JsonSerializer.Serialize(command, JsonOpts), Encoding.UTF8, "application/json");
        var res = await _http.PostAsync(path, content, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<GccGeneratedPiecesSaveResult>(await res.Content.ReadAsStringAsync(ct), JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }

    /// <summary>
    /// The create a project's drafts are stored under, or null when it has none yet. Only a 404 means
    /// none: anything else read as "none" would mint a second create for the project.
    /// </summary>
    public async Task<GccCreateDto?> GetProjectBackingCreateAsync(Guid projectId, CancellationToken ct = default)
    {
        var res = await _http.GetAsync($"repo/content-creator/projects/{projectId}/backing-create", ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<GccCreateDto>(json, JsonOpts);
    }

    /// <summary>Start a generate run on a project; a refusal comes back in the result, not as a fault.</summary>
    public Task<GccGenerateJobStartResult> StartGenerateJobAsync(
        StartGccGenerateJobCommand command, CancellationToken ct = default) =>
        PostAsync<GccGenerateJobStartResult>("repo/content-creator/generate-jobs", command, ct);

    /// <summary>Null when the job is gone or already finished.</summary>
    public Task<GccGenerateJobDto?> CompleteGenerateJobAsync(Guid id, string resultJson, CancellationToken ct = default) =>
        FinishGenerateJobAsync($"repo/content-creator/generate-jobs/{id}/complete", new CompleteGccGenerateJobCommand(resultJson), ct);

    /// <summary>Null when the job is gone or already finished.</summary>
    public Task<GccGenerateJobDto?> FailGenerateJobAsync(Guid id, string error, CancellationToken ct = default) =>
        FinishGenerateJobAsync($"repo/content-creator/generate-jobs/{id}/fail", new FailGccGenerateJobCommand(error), ct);

    /// <summary>Fail every running generate job. GeekAPI calls this once, at startup.</summary>
    public async Task<int> FailInterruptedGenerateJobsAsync(string error, CancellationToken ct = default)
    {
        var content = new StringContent(
            JsonSerializer.Serialize(new FailInterruptedGccGenerateJobsCommand(error), JsonOpts),
            Encoding.UTF8, "application/json");
        var res = await _http.PostAsync("repo/content-creator/generate-jobs/fail-interrupted", content, ct);
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<int>(await res.Content.ReadAsStringAsync(ct), JsonOpts);
    }

    private async Task<GccGenerateJobDto?> FinishGenerateJobAsync(string path, object body, CancellationToken ct)
    {
        var content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
        var res = await _http.PutAsync(path, content, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<GccGenerateJobDto>(await res.Content.ReadAsStringAsync(ct), JsonOpts);
    }

    private async Task<T?> GetAsync<T>(string path, CancellationToken ct) where T : class
    {
        try
        {
            var res = await _http.GetAsync(path, ct);
            if (!res.IsSuccessStatusCode) return null;
            var json = await res.Content.ReadAsStringAsync(ct);
            return JsonSerializer.Deserialize<T>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GET {Path} failed", path);
            throw;
        }
    }

    private async Task<IReadOnlyList<T>> GetListAsync<T>(string path, CancellationToken ct)
    {
        try
        {
            var res = await _http.GetAsync(path, ct);
            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException(
                    $"GET {path} failed with {(int)res.StatusCode}: {TruncateBody(body)}");
            }

            var json = await res.Content.ReadAsStringAsync(ct);
            return JsonSerializer.Deserialize<List<T>>(json, JsonOpts) ?? new List<T>();
        }
        catch (HttpRequestException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GET list {Path} failed", path);
            throw;
        }
    }

    private static string TruncateBody(string body) =>
        string.IsNullOrWhiteSpace(body) ? "(empty)" : (body.Length <= 240 ? body : body[..240]);

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken ct)
    {
        var content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
        var res = await _http.PostAsync(path, content, ct);
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<T>(json, JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }

    private async Task<T> PatchAsync<T>(string path, object body, CancellationToken ct)
    {
        var content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
        var req = new HttpRequestMessage(HttpMethod.Patch, path) { Content = content };
        var res = await _http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<T>(json, JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }

    private async Task<bool> DeleteAsync(string path, CancellationToken ct)
    {
        var res = await _http.DeleteAsync(path, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        res.EnsureSuccessStatusCode();
        return true;
    }

    private async Task<T> PutAsync<T>(string path, object body, CancellationToken ct)
    {
        var content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
        var res = await _http.PutAsync(path, content, ct);
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<T>(json, JsonOpts)
            ?? throw new InvalidOperationException($"Empty response from {path}");
    }
}
