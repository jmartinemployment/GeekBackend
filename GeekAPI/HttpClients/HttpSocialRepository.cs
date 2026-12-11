using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// repo/social/* over the GeekRepository client, the <see cref="ISocialStore"/> GeekAPI's social
/// services call. A status code is read and answered as a Result carrying a
/// <see cref="SocialFailureCodes"/> value: 404 is not_found, 400 is invalid_request, 409 is conflict
/// (a lost race the caller handles), and everything else, an unreachable or slow GeekRepository
/// included, is store_unavailable. Nothing here calls EnsureSuccessStatusCode and nothing turns a
/// failure into an empty list, so a store that is down is never read as "nothing there".
/// Logs carry the status and the route, never a body or a query string: the body is a comment, a
/// token's ciphertext or a person's name.
/// </summary>
public sealed class HttpSocialRepository : ISocialStore, ISocialAccountRemover
{
    /// <summary>The header every tenant-scoped call carries; GeekRepository refuses a call without it.</summary>
    public const string TenantHeader = "X-Social-Tenant-Id";

    private const int MessageLimit = 300;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly ILogger<HttpSocialRepository> _logger;

    public HttpSocialRepository(HttpClient http, ILogger<HttpSocialRepository> logger)
    {
        _http = http;
        _logger = logger;
    }

    // ----- Tenants -----

    public Task<Result<SocialTenant>> GetTenantByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        SendAsync<SocialTenant>(null, HttpMethod.Get, $"repo/social/tenants/by-owner/{ownerUserId}", null, ct);

    public Task<Result<SocialTenant>> GetTenantAsync(Guid tenantId, CancellationToken ct = default) =>
        SendAsync<SocialTenant>(null, HttpMethod.Get, $"repo/social/tenants/{tenantId}", null, ct);

    public Task<Result<SocialTenant>> CreateTenantAsync(CreateSocialTenantCommand command, CancellationToken ct = default) =>
        SendAsync<SocialTenant>(null, HttpMethod.Post, "repo/social/tenants", command, ct);

    public Task<Result<SocialTenant>> AcceptAiTermsAsync(Guid tenantId, DateTime at, CancellationToken ct = default) =>
        SendAsync<SocialTenant>(null, HttpMethod.Post, $"repo/social/tenants/{tenantId}/ai-terms", new SocialAcceptAiTermsCommand { At = at }, ct);

    // ----- Accounts -----

    public Task<Result<SocialAccount>> ConnectAccountAsync(Guid tenantId, ConnectSocialAccountCommand command, CancellationToken ct = default) =>
        SendAsync<SocialAccount>(tenantId, HttpMethod.Post, "repo/social/accounts", command, ct);

    public async Task<Result<IReadOnlyList<SocialAccount>>> ListAccountsAsync(Guid tenantId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<SocialAccount>>(tenantId, HttpMethod.Get, "repo/social/accounts", null, ct).ConfigureAwait(false));

    public Task<Result<SocialAccount>> GetAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        SendAsync<SocialAccount>(tenantId, HttpMethod.Get, $"repo/social/accounts/{accountId}", null, ct);

    public Task<Result<SocialAccountCredential>> GetCredentialAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        SendAsync<SocialAccountCredential>(tenantId, HttpMethod.Get, $"repo/social/accounts/{accountId}/credential", null, ct);

    public Task<Result<SocialAccount>> StoreTokenAsync(Guid tenantId, Guid accountId, StoreSocialTokenCommand command, CancellationToken ct = default) =>
        SendAsync<SocialAccount>(tenantId, HttpMethod.Put, $"repo/social/accounts/{accountId}/token", command, ct);

    public Task<Result<SocialAccount>> MarkReconnectRequiredAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        SendAsync<SocialAccount>(tenantId, HttpMethod.Post, $"repo/social/accounts/{accountId}/reconnect-required", new { }, ct);

    public Task<Result<SocialAccount>> UpdateSettingsAsync(Guid tenantId, Guid accountId, UpdateSocialAccountSettingsCommand command, CancellationToken ct = default) =>
        SendAsync<SocialAccount>(tenantId, HttpMethod.Put, $"repo/social/accounts/{accountId}/settings", command, ct);

    public Task<Result<SocialDisconnectCounts>> RemoveAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        SendAsync<SocialDisconnectCounts>(tenantId, HttpMethod.Delete, $"repo/social/accounts/{accountId}", null, ct);

    public Task<Result<int>> RemoveAccountsOfPlatformUserAsync(IReadOnlyList<string> platforms, string platformUserId, string? confirmationCode, DateTime at, CancellationToken ct = default) =>
        RemoveAccountsOfPlatformUserAsync(platforms, platformUserId, confirmationCode, at, 0, ct);

    public Task<Result<int>> RemoveAccountsOfPlatformUserAsync(IReadOnlyList<string> platforms, string platformUserId, string? confirmationCode, DateTime at, int additionalAccountsRemoved, CancellationToken ct = default) =>
        SendAsync<int>(null, HttpMethod.Post, "repo/social/accounts/remove-by-platform-user",
            new RemoveByPlatformUserBody { Platforms = platforms.ToList(), PlatformUserId = platformUserId, ConfirmationCode = confirmationCode, At = at, AdditionalAccountsRemoved = additionalAccountsRemoved }, ct);

    public Task<Result<SocialDeletionRequest>> GetDeletionRequestAsync(string confirmationCode, CancellationToken ct = default) =>
        SendAsync<SocialDeletionRequest>(null, HttpMethod.Get, $"repo/social/deletion-requests/{Uri.EscapeDataString(confirmationCode)}", null, ct);

    // ----- Business logins -----

    public Task<Result<BusinessConnection>> ConnectBusinessAsync(Guid tenantId, ConnectBusinessCommand command, CancellationToken ct = default) =>
        SendAsync<BusinessConnection>(tenantId, HttpMethod.Post, "repo/social/businesses", command, ct);

    public async Task<Result<IReadOnlyList<BusinessAsset>>> ReplaceBusinessAssetsAsync(
        Guid tenantId, Guid businessConnectionId, ReplaceBusinessAssetsCommand command, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<BusinessAsset>>(
            tenantId, HttpMethod.Put, $"repo/social/businesses/{businessConnectionId}/assets", command, ct).ConfigureAwait(false));

    public async Task<Result<IReadOnlyList<BusinessConnection>>> ListBusinessConnectionsAsync(Guid tenantId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<BusinessConnection>>(tenantId, HttpMethod.Get, "repo/social/businesses", null, ct).ConfigureAwait(false));

    public async Task<Result<IReadOnlyList<BusinessAsset>>> ListBusinessAssetsAsync(Guid tenantId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<BusinessAsset>>(tenantId, HttpMethod.Get, "repo/social/businesses/assets", null, ct).ConfigureAwait(false));

    public Task<Result<BusinessCredential>> GetBusinessCredentialAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct = default) =>
        SendAsync<BusinessCredential>(tenantId, HttpMethod.Get, $"repo/social/businesses/{businessConnectionId}/credential", null, ct);

    public Task<Result<BusinessConnection>> StoreBusinessTokenAsync(Guid tenantId, Guid businessConnectionId, StoreSocialTokenCommand command, CancellationToken ct = default) =>
        SendAsync<BusinessConnection>(tenantId, HttpMethod.Put, $"repo/social/businesses/{businessConnectionId}/token", command, ct);

    public Task<Result<BusinessConnection>> MarkBusinessReconnectRequiredAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct = default) =>
        SendAsync<BusinessConnection>(tenantId, HttpMethod.Post, $"repo/social/businesses/{businessConnectionId}/reconnect-required", new { }, ct);

    // ----- Posts -----

    public Task<Result<SocialPost>> RecordPostAsync(Guid tenantId, RecordSocialPostCommand command, CancellationToken ct = default) =>
        SendAsync<SocialPost>(tenantId, HttpMethod.Post, "repo/social/posts", command, ct);

    public async Task<Result<IReadOnlyList<SocialPost>>> ListPostsAsync(Guid tenantId, Guid accountId, int limit, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<SocialPost>>(
            tenantId, HttpMethod.Get, $"repo/social/posts?accountId={accountId}&limit={limit}", null, ct).ConfigureAwait(false));

    // ----- Engagement events -----

    public async Task<Result<bool>> RecordEventAsync(EngagementEvent engagementEvent, CancellationToken ct = default)
    {
        var result = await SendAsync<SocialEventStored>(null, HttpMethod.Post, "repo/social/events", engagementEvent, ct).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<bool>.Success(result.Value!.Inserted)
            : Result<bool>.Failure(result.Error ?? "Recording the event failed.", result.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
    }

    public Task<Result<EngagementEvent>> GetEventAsync(Guid tenantId, Guid eventId, CancellationToken ct = default) =>
        SendAsync<EngagementEvent>(tenantId, HttpMethod.Get, $"repo/social/events/{eventId}", null, ct);

    public async Task<Result<IReadOnlyList<EngagementEvent>>> ListEventsAsync(Guid tenantId, string triageState, Guid? accountId, int limit, CancellationToken ct = default)
    {
        var path = new StringBuilder("repo/social/events?limit=").Append(limit)
            .Append("&triageState=").Append(Uri.EscapeDataString(triageState ?? string.Empty));
        if (accountId is not null) path.Append("&accountId=").Append(accountId.Value);
        return AsReadOnly(await SendAsync<List<EngagementEvent>>(tenantId, HttpMethod.Get, path.ToString(), null, ct).ConfigureAwait(false));
    }

    public Task<Result<EngagementEvent>> GetEventAcrossTenantsAsync(Guid eventId, CancellationToken ct = default) =>
        SendAsync<EngagementEvent>(null, HttpMethod.Get, $"repo/social/events/{eventId}/across-tenants", null, ct);

    public async Task<Result<IReadOnlyList<EngagementEvent>>> ListUntriagedEventsAsync(int limit, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<EngagementEvent>>(null, HttpMethod.Get, $"repo/social/events/untriaged?limit={limit}", null, ct).ConfigureAwait(false));

    public Task<Result<EngagementEvent>> RecordTriageOutcomeAsync(Guid tenantId, Guid eventId, RecordTriageOutcomeCommand command, CancellationToken ct = default) =>
        SendAsync<EngagementEvent>(tenantId, HttpMethod.Post, $"repo/social/events/{eventId}/triage", command, ct);

    // ----- Reply drafts -----

    public Task<Result<ReplyDraft>> CreateDraftAsync(Guid tenantId, CreateReplyDraftCommand command, CancellationToken ct = default) =>
        SendAsync<ReplyDraft>(tenantId, HttpMethod.Post, "repo/social/drafts", command, ct);

    public Task<Result<ReplyDraft>> GetDraftAsync(Guid tenantId, Guid draftId, CancellationToken ct = default) =>
        SendAsync<ReplyDraft>(tenantId, HttpMethod.Get, $"repo/social/drafts/{draftId}", null, ct);

    public async Task<Result<IReadOnlyList<ReplyDraft>>> ListDraftsAsync(Guid tenantId, string? status, Guid? accountId, int limit, CancellationToken ct = default)
    {
        var path = new StringBuilder("repo/social/drafts?limit=").Append(limit);
        if (status is not null) path.Append("&status=").Append(Uri.EscapeDataString(status));
        if (accountId is not null) path.Append("&accountId=").Append(accountId.Value);
        return AsReadOnly(await SendAsync<List<ReplyDraft>>(tenantId, HttpMethod.Get, path.ToString(), null, ct).ConfigureAwait(false));
    }

    public async Task<Result<IReadOnlyList<ReplyDraft>>> ListDraftsAcrossTenantsAsync(string status, int limit, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<ReplyDraft>>(
            null, HttpMethod.Get, $"repo/social/drafts/across-tenants?status={Uri.EscapeDataString(status ?? string.Empty)}&limit={limit}", null, ct).ConfigureAwait(false));

    public Task<Result<ReplyDraft>> EditDraftAsync(Guid tenantId, Guid draftId, EditReplyDraftCommand command, CancellationToken ct = default) =>
        SendAsync<ReplyDraft>(tenantId, HttpMethod.Put, $"repo/social/drafts/{draftId}/text", command, ct);

    public Task<Result<ReplyDraft>> TransitionDraftAsync(Guid tenantId, Guid draftId, TransitionReplyDraftCommand command, CancellationToken ct = default) =>
        SendAsync<ReplyDraft>(tenantId, HttpMethod.Post, $"repo/social/drafts/{draftId}/transition", command, ct);

    // ----- Audit -----

    public Task<Result<ActionAudit>> RecordAuditAsync(Guid tenantId, ActionAudit audit, CancellationToken ct = default) =>
        SendAsync<ActionAudit>(tenantId, HttpMethod.Post, "repo/social/audit", audit, ct);

    public async Task<Result<IReadOnlyList<ActionAudit>>> ListAuditAsync(Guid tenantId, Guid? accountId, int limit, CancellationToken ct = default)
    {
        var path = new StringBuilder("repo/social/audit?limit=").Append(limit);
        if (accountId is not null) path.Append("&accountId=").Append(accountId.Value);
        return AsReadOnly(await SendAsync<List<ActionAudit>>(tenantId, HttpMethod.Get, path.ToString(), null, ct).ConfigureAwait(false));
    }

    // ----- Status -----

    public Task<Result<SocialStepFailure>> RecordStepFailureAsync(RecordSocialStepFailureCommand command, CancellationToken ct = default) =>
        SendAsync<SocialStepFailure>(
            command.TenantId, HttpMethod.Post, "repo/social/status/failures",
            new RecordSocialStepFailureCommand { Step = command.Step, Code = command.Code, At = command.At }, ct);

    public Task<Result<SocialTenantStatus>> GetTenantStatusAsync(Guid tenantId, int failureLimit, CancellationToken ct = default) =>
        SendAsync<SocialTenantStatus>(tenantId, HttpMethod.Get, $"repo/social/status?failureLimit={failureLimit}", null, ct);

    // ----- Held posts -----

    public Task<Result<HeldPost>> HoldPostAsync(Guid tenantId, HoldPostCommand command, CancellationToken ct = default) =>
        SendAsync<HeldPost>(tenantId, HttpMethod.Post, "repo/social/held-posts", command, ct);

    public async Task<Result<IReadOnlyList<HeldPost>>> ListHeldPostsAsync(Guid tenantId, int limit, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<HeldPost>>(
            tenantId, HttpMethod.Get, $"repo/social/held-posts?limit={limit}", null, ct).ConfigureAwait(false));

    public async Task<Result<IReadOnlyList<HeldPost>>> ListQueuedHeldPostsAsync(CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<HeldPost>>(
            null, HttpMethod.Get, "repo/social/held-posts/queued", null, ct).ConfigureAwait(false));

    public Task<Result<HeldPost>> CancelHeldPostAsync(Guid tenantId, Guid heldPostId, HeldPostAtCommand command, CancellationToken ct = default) =>
        SendAsync<HeldPost>(tenantId, HttpMethod.Post, $"repo/social/held-posts/{heldPostId}/cancel", command, ct);

    public Task<Result<HeldPost>> ClaimHeldPostAsync(Guid heldPostId, HeldPostAtCommand command, CancellationToken ct = default) =>
        SendAsync<HeldPost>(null, HttpMethod.Post, $"repo/social/held-posts/{heldPostId}/claim", command, ct);

    public Task<Result<HeldPostTarget>> RecordHeldTargetOutcomeAsync(Guid heldPostId, Guid targetId, RecordHeldTargetOutcomeCommand command, CancellationToken ct = default) =>
        SendAsync<HeldPostTarget>(null, HttpMethod.Put, $"repo/social/held-posts/{heldPostId}/targets/{targetId}", command, ct);

    public Task<Result<HeldPost>> FinishHeldPostAsync(Guid heldPostId, FinishHeldPostCommand command, CancellationToken ct = default) =>
        SendAsync<HeldPost>(null, HttpMethod.Post, $"repo/social/held-posts/{heldPostId}/finish", command, ct);

    public Task<Result<SocialStaleHeldPosts>> FailStaleHeldPostsAsync(FailStaleHeldPostsCommand command, CancellationToken ct = default) =>
        SendAsync<SocialStaleHeldPosts>(null, HttpMethod.Post, "repo/social/held-posts/fail-stale", command, ct);

    // ----- Retention and recovery -----

    public Task<Result<SocialPurgeResult>> PurgeExpiredAsync(DateTime asOf, CancellationToken ct = default) =>
        SendAsync<SocialPurgeResult>(null, HttpMethod.Post, "repo/social/maintenance/purge", new SocialPurgeCommand { AsOf = asOf }, ct);

    public Task<Result<SocialInterruptedSends>> FailInterruptedSendsAsync(DateTime at, CancellationToken ct = default) =>
        SendAsync<SocialInterruptedSends>(
            null, HttpMethod.Post, "repo/social/maintenance/fail-interrupted-sends", new SocialFailInterruptedSendsCommand { At = at }, ct);

    // ----- transport -----

    private static Result<IReadOnlyList<T>> AsReadOnly<T>(Result<List<T>> result) =>
        result.IsSuccess
            ? Result<IReadOnlyList<T>>.Success(result.Value!)
            : Result<IReadOnlyList<T>>.Failure(result.Error ?? "The list failed.", result.ErrorCode ?? SocialFailureCodes.StoreUnavailable);

    private async Task<Result<T>> SendAsync<T>(Guid? tenantId, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (tenantId is { } tenant)
            {
                if (tenant == Guid.Empty) return Result<T>.Failure("A tenant is required.", SocialFailureCodes.InvalidRequest);
                request.Headers.Add(TenantHeader, tenant.ToString());
            }
            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            return await ReadAsync<T>(response, method, path, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "GeekRepository unreachable for {Method} {Path}.", method.Method, Route(path));
            return Unavailable<T>("GeekRepository unreachable.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("GeekRepository timed out for {Method} {Path}.", method.Method, Route(path));
            return Unavailable<T>("GeekRepository timed out.");
        }
    }

    private async Task<Result<T>> ReadAsync<T>(HttpResponseMessage response, HttpMethod method, string path, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var message = await ReadMessageAsync(response, ct).ConfigureAwait(false);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound when message is not null:
                    return Result<T>.Failure(message, SocialFailureCodes.NotFound);
                case HttpStatusCode.BadRequest:
                    return Result<T>.Failure(message ?? "GeekRepository refused the request.", SocialFailureCodes.InvalidRequest);
                case HttpStatusCode.Conflict:
                    return Result<T>.Failure(message ?? "The record changed; read it again.", SocialFailureCodes.Conflict);
                default:
                    // A 404 with no message is a route GeekRepository does not have, not a missing record.
                    _logger.LogError("GeekRepository answered {Status} for {Method} {Path}.", (int)response.StatusCode, method.Method, Route(path));
                    return Unavailable<T>($"GeekRepository answered {(int)response.StatusCode}.");
            }
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOpts, ct).ConfigureAwait(false);
            if (value is not null) return Result<T>.Success(value);

            _logger.LogError("GeekRepository answered an empty body for {Method} {Path}.", method.Method, Route(path));
            return Unavailable<T>("GeekRepository answered an empty body.");
        }
        catch (JsonException)
        {
            _logger.LogError("GeekRepository answered a body that did not parse for {Method} {Path}.", method.Method, Route(path));
            return Unavailable<T>("GeekRepository answered a body that did not parse.");
        }
    }

    /// <summary>The plain-text message GeekRepository's social controllers send with a refusal, or null when the body is empty.</summary>
    private static async Task<string?> ReadMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
        if (text.Length == 0) return null;
        return text.Length <= MessageLimit ? text : text[..MessageLimit];
    }

    private static Result<T> Unavailable<T>(string message) => Result<T>.Failure(message, SocialFailureCodes.StoreUnavailable);

    /// <summary>The route without its query string.</summary>
    private static string Route(string path)
    {
        var q = path.IndexOf('?', StringComparison.Ordinal);
        return q < 0 ? path : path[..q];
    }
}
