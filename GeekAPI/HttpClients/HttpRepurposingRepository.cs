using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// repo/repurposing/* over the GeekRepository client: the same store interfaces GeekRepository implements over Postgres, so GeekAPI's
/// routes and its worker call one shape on either side. A refusal is read from GeekRepository's body (<c>{ code, message }</c>, the
/// RepurposingRefusal its controllers send) and answered with that code: invalid_request, not_found, conflict or lock_lost. Anything
/// else, an unreachable or slow GeekRepository, a 404 with no refusal (a route it does not have), a 5xx or a body that does not parse,
/// is store_unavailable and logged. Nothing here turns a failure into an empty list, so a store that is down is never read as
/// "nothing there". Logs carry the status and the route, never a body or a query string: a body is a person's text.
/// </summary>
public sealed class HttpRepurposingRepository(HttpClient http, ILogger<HttpRepurposingRepository> logger)
    : IRepurposingTenantStore, IRepurposeWorkflowStore, IWorkflowStepLogStore, IRepurposingCtaStore, IHeldPostStore, IHeldPostSendingStore,
      ISocialAccountStore, IConnectChoiceStore
{
    /// <summary>The header every tenant-scoped call carries; GeekRepository refuses a tenant-scoped call without it.</summary>
    public const string TenantHeader = "X-Repurposing-Tenant-Id";

    private const int MessageLimit = 300;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    // ----- Tenants -----

    public Task<Result<RepurposingTenant>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        SendAsync<RepurposingTenant>(null, HttpMethod.Get, $"repo/repurposing/tenants/by-owner/{ownerUserId}", null, ct);

    Task<Result<RepurposingTenant>> IRepurposingTenantStore.GetAsync(Guid tenantId, CancellationToken ct) =>
        SendAsync<RepurposingTenant>(null, HttpMethod.Get, $"repo/repurposing/tenants/{tenantId}", null, ct);

    public Task<Result<RepurposingTenant>> CreateAsync(CreateRepurposingTenantCommand command, CancellationToken ct = default) =>
        SendAsync<RepurposingTenant>(null, HttpMethod.Post, "repo/repurposing/tenants", command, ct);

    // ----- Workflows -----

    Task<Result<RepurposeWorkflow>> IRepurposeWorkflowStore.CreateAsync(Guid tenantId, CreateRepurposeWorkflowCommand command, CancellationToken ct) =>
        SendAsync<RepurposeWorkflow>(tenantId, HttpMethod.Post, "repo/repurposing/workflows", command, ct);

    Task<Result<RepurposeWorkflow>> IRepurposeWorkflowStore.GetAsync(Guid tenantId, Guid workflowId, CancellationToken ct) =>
        SendAsync<RepurposeWorkflow>(tenantId, HttpMethod.Get, $"repo/repurposing/workflows/{workflowId}", null, ct);

    async Task<Result<IReadOnlyList<RepurposeWorkflow>>> IRepurposeWorkflowStore.ListAsync(Guid tenantId, int limit, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<RepurposeWorkflow>>(tenantId, HttpMethod.Get, $"repo/repurposing/workflows?limit={Num(limit)}", null, ct).ConfigureAwait(false));

    public async Task<Result<IReadOnlyList<RecoverableWorkflow>>> ListRecoverableAsync(CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<RecoverableWorkflow>>(null, HttpMethod.Get, "repo/repurposing/worker/recoverable", null, ct).ConfigureAwait(false));

    public Task<Result<WorkflowClaim>> ClaimAsync(Guid workflowId, ClaimWorkflowCommand command, CancellationToken ct = default) =>
        SendAsync<WorkflowClaim>(null, HttpMethod.Post, $"repo/repurposing/worker/workflows/{workflowId}/claim", command, ct);

    public Task<Result<WorkflowLease>> RenewLockAsync(Guid workflowId, RenewWorkflowLockCommand command, CancellationToken ct = default) =>
        SendAsync<WorkflowLease>(null, HttpMethod.Post, $"repo/repurposing/worker/workflows/{workflowId}/renew", command, ct);

    public Task<Result<RepurposeWorkflow>> AdvanceAsync(Guid workflowId, AdvanceWorkflowCommand command, CancellationToken ct = default) =>
        SendAsync<RepurposeWorkflow>(null, HttpMethod.Post, $"repo/repurposing/worker/workflows/{workflowId}/advance", command, ct);

    public Task<Result<RepurposeWorkflow>> WaitForVpsAsync(Guid workflowId, WaitForVpsCommand command, CancellationToken ct = default) =>
        SendAsync<RepurposeWorkflow>(null, HttpMethod.Post, $"repo/repurposing/worker/workflows/{workflowId}/wait-for-vps", command, ct);

    public Task<Result<RepurposeWorkflow>> ReleaseAsync(Guid workflowId, ReleaseWorkflowCommand command, CancellationToken ct = default) =>
        SendAsync<RepurposeWorkflow>(null, HttpMethod.Post, $"repo/repurposing/worker/workflows/{workflowId}/release", command, ct);

    public Task<Result<RepurposeWorkflow>> FailAsync(Guid workflowId, FailWorkflowCommand command, CancellationToken ct = default) =>
        SendAsync<RepurposeWorkflow>(null, HttpMethod.Post, $"repo/repurposing/worker/workflows/{workflowId}/fail", command, ct);

    public Task<Result<RepurposeWorkflow>> ResumeAfterVpsAsync(Guid tenantId, Guid workflowId, ResumeAfterVpsCommand command, CancellationToken ct = default) =>
        SendAsync<RepurposeWorkflow>(tenantId, HttpMethod.Post, $"repo/repurposing/workflows/{workflowId}/vps-completed", command, ct);

    public Task<Result<RepurposeWorkflow>> FailAfterVpsAsync(Guid tenantId, Guid workflowId, FailAfterVpsCommand command, CancellationToken ct = default) =>
        SendAsync<RepurposeWorkflow>(tenantId, HttpMethod.Post, $"repo/repurposing/workflows/{workflowId}/vps-failed", command, ct);

    public async Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<VpsWait>>(null, HttpMethod.Get, "repo/repurposing/worker/vps-waits", null, ct).ConfigureAwait(false));

    public Task<Result<RepurposeWorkflow>> ExpireVpsWaitAsync(Guid workflowId, ExpireVpsWaitCommand command, CancellationToken ct = default) =>
        SendAsync<RepurposeWorkflow>(null, HttpMethod.Post, $"repo/repurposing/worker/workflows/{workflowId}/expire-vps-wait", command, ct);

    public async Task<Result<IReadOnlyList<HeldPost>>> CompleteWithHeldPostsAsync(Guid workflowId, CompleteWorkflowCommand command, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<HeldPost>>(null, HttpMethod.Post, $"repo/repurposing/worker/workflows/{workflowId}/complete", command, ct).ConfigureAwait(false));

    public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid tenantId, Guid mediaId, CancellationToken ct = default) =>
        SendAsync<MediaReference>(tenantId, HttpMethod.Get, $"repo/repurposing/media/{mediaId}/referenced", null, ct);

    // ----- Step logs -----

    public Task<Result<WorkflowStepLog>> StartAsync(Guid workflowId, StartStepLogCommand command, CancellationToken ct = default) =>
        SendAsync<WorkflowStepLog>(null, HttpMethod.Post, $"repo/repurposing/worker/workflows/{workflowId}/step-logs", command, ct);

    public Task<Result<WorkflowStepLog>> FinishAsync(Guid workflowId, Guid stepLogId, FinishStepLogCommand command, CancellationToken ct = default) =>
        SendAsync<WorkflowStepLog>(null, HttpMethod.Post, $"repo/repurposing/worker/workflows/{workflowId}/step-logs/{stepLogId}/finish", command, ct);

    async Task<Result<IReadOnlyList<WorkflowStepLog>>> IWorkflowStepLogStore.ListAsync(Guid tenantId, Guid workflowId, long? afterSeq, int limit, CancellationToken ct)
    {
        var query = afterSeq is { } after ? $"?after={Num(after)}&limit={Num(limit)}" : $"?limit={Num(limit)}";
        return AsReadOnly(await SendAsync<List<WorkflowStepLog>>(tenantId, HttpMethod.Get, $"repo/repurposing/workflows/{workflowId}/step-logs{query}", null, ct).ConfigureAwait(false));
    }

    // ----- CTA library -----

    async Task<Result<IReadOnlyList<RepurposingCta>>> IRepurposingCtaStore.ListAsync(Guid tenantId, bool activeOnly, int limit, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<RepurposingCta>>(tenantId, HttpMethod.Get,
            $"repo/repurposing/ctas?activeOnly={(activeOnly ? "true" : "false")}&limit={Num(limit)}", null, ct).ConfigureAwait(false));

    Task<Result<RepurposingCta>> IRepurposingCtaStore.GetAsync(Guid tenantId, Guid ctaId, CancellationToken ct) =>
        SendAsync<RepurposingCta>(tenantId, HttpMethod.Get, $"repo/repurposing/ctas/{ctaId}", null, ct);

    Task<Result<RepurposingCta>> IRepurposingCtaStore.CreateAsync(Guid tenantId, SaveRepurposingCtaCommand command, CancellationToken ct) =>
        SendAsync<RepurposingCta>(tenantId, HttpMethod.Post, "repo/repurposing/ctas", command, ct);

    Task<Result<RepurposingCta>> IRepurposingCtaStore.UpdateAsync(Guid tenantId, Guid ctaId, SaveRepurposingCtaCommand command, CancellationToken ct) =>
        SendAsync<RepurposingCta>(tenantId, HttpMethod.Put, $"repo/repurposing/ctas/{ctaId}", command, ct);

    Task<Result<bool>> IRepurposingCtaStore.DeleteAsync(Guid tenantId, Guid ctaId, CancellationToken ct) =>
        SendAsync<bool>(tenantId, HttpMethod.Delete, $"repo/repurposing/ctas/{ctaId}", null, ct);

    // ----- Held posts -----

    async Task<Result<IReadOnlyList<HeldPost>>> IHeldPostStore.ListAsync(Guid tenantId, string? status, int limit, CancellationToken ct)
    {
        var query = status is null ? $"?limit={Num(limit)}" : $"?status={Uri.EscapeDataString(status)}&limit={Num(limit)}";
        return AsReadOnly(await SendAsync<List<HeldPost>>(tenantId, HttpMethod.Get, $"repo/repurposing/held-posts{query}", null, ct).ConfigureAwait(false));
    }

    Task<Result<HeldPost>> IHeldPostStore.GetAsync(Guid tenantId, Guid heldPostId, CancellationToken ct) =>
        SendAsync<HeldPost>(tenantId, HttpMethod.Get, $"repo/repurposing/held-posts/{heldPostId}", null, ct);

    public Task<Result<HeldPost>> UpdateDraftAsync(Guid tenantId, Guid heldPostId, UpdateHeldPostDraftCommand command, CancellationToken ct = default) =>
        SendAsync<HeldPost>(tenantId, HttpMethod.Patch, $"repo/repurposing/held-posts/{heldPostId}", command, ct);

    Task<Result<bool>> IHeldPostStore.DeleteAsync(Guid tenantId, Guid heldPostId, CancellationToken ct) =>
        SendAsync<bool>(tenantId, HttpMethod.Delete, $"repo/repurposing/held-posts/{heldPostId}", null, ct);

    Task<Result<HeldPost>> IHeldPostStore.ScheduleAsync(Guid tenantId, Guid heldPostId, ScheduleHeldPostCommand command, CancellationToken ct) =>
        SendAsync<HeldPost>(tenantId, HttpMethod.Post, $"repo/repurposing/held-posts/{heldPostId}/schedule", command, ct);

    Task<Result<HeldPost>> IHeldPostStore.UnscheduleAsync(Guid tenantId, Guid heldPostId, CancellationToken ct) =>
        SendAsync<HeldPost>(tenantId, HttpMethod.Post, $"repo/repurposing/held-posts/{heldPostId}/unschedule", null, ct);

    // ----- The sender -----

    async Task<Result<IReadOnlyList<SenderHeldPost>>> IHeldPostSendingStore.ListForSenderAsync(CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<SenderHeldPost>>(null, HttpMethod.Get, "repo/repurposing/sender/held-posts", null, ct).ConfigureAwait(false));

    Task<Result<HeldPostForSending>> IHeldPostSendingStore.ReadScheduledAsync(Guid heldPostId, ReadScheduledHeldPostCommand command, CancellationToken ct) =>
        SendAsync<HeldPostForSending>(null, HttpMethod.Post, $"repo/repurposing/sender/held-posts/{heldPostId}/read", command, ct);

    Task<Result<HeldPost>> IHeldPostSendingStore.PrepareAsync(Guid heldPostId, PrepareHeldPostCommand command, CancellationToken ct) =>
        SendAsync<HeldPost>(null, HttpMethod.Post, $"repo/repurposing/sender/held-posts/{heldPostId}/prepare", command, ct);

    Task<Result<HeldPostForSending>> IHeldPostSendingStore.ClaimAsync(Guid heldPostId, ClaimHeldPostCommand command, CancellationToken ct) =>
        SendAsync<HeldPostForSending>(null, HttpMethod.Post, $"repo/repurposing/sender/held-posts/{heldPostId}/claim", command, ct);

    Task<Result<HeldPost>> IHeldPostSendingStore.RenewClaimAsync(Guid heldPostId, RenewHeldPostClaimCommand command, CancellationToken ct) =>
        SendAsync<HeldPost>(null, HttpMethod.Post, $"repo/repurposing/sender/held-posts/{heldPostId}/renew", command, ct);

    Task<Result<HeldPost>> IHeldPostSendingStore.FinishAsync(Guid heldPostId, FinishHeldPostCommand command, CancellationToken ct) =>
        SendAsync<HeldPost>(null, HttpMethod.Post, $"repo/repurposing/sender/held-posts/{heldPostId}/finish", command, ct);

    async Task<Result<IReadOnlyList<HeldPost>>> IHeldPostSendingStore.FailStaleAsync(FailStaleHeldPostsCommand command, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<HeldPost>>(null, HttpMethod.Post, "repo/repurposing/sender/held-posts/fail-stale", command, ct).ConfigureAwait(false));

    // ----- Connected accounts -----

    async Task<Result<IReadOnlyList<SocialAccount>>> ISocialAccountStore.ListAsync(Guid tenantId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<SocialAccount>>(tenantId, HttpMethod.Get, "repo/repurposing/accounts", null, ct).ConfigureAwait(false));

    Task<Result<SocialAccount>> ISocialAccountStore.ConnectAsync(Guid tenantId, ConnectSocialAccountCommand command, CancellationToken ct) =>
        SendAsync<SocialAccount>(tenantId, HttpMethod.Post, "repo/repurposing/accounts", command, ct);

    Task<Result<DisconnectedSocialAccount>> ISocialAccountStore.DisconnectAsync(Guid tenantId, Guid accountId, CancellationToken ct) =>
        SendAsync<DisconnectedSocialAccount>(tenantId, HttpMethod.Delete, $"repo/repurposing/accounts/{accountId}", null, ct);

    Task<Result<SocialAccountTokens>> ISocialAccountStore.GetTokensAsync(Guid tenantId, Guid accountId, CancellationToken ct) =>
        SendAsync<SocialAccountTokens>(tenantId, HttpMethod.Get, $"repo/repurposing/accounts/{accountId}/tokens", null, ct);

    Task<Result<SocialAccountTokens>> ISocialAccountStore.GetTokensForSenderAsync(Guid accountId, CancellationToken ct) =>
        SendAsync<SocialAccountTokens>(null, HttpMethod.Get, $"repo/repurposing/sender/accounts/{accountId}/tokens", null, ct);

    Task<Result<SocialAccountTokens>> ISocialAccountStore.RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct) =>
        SendAsync<SocialAccountTokens>(null, HttpMethod.Post, $"repo/repurposing/sender/accounts/{accountId}/renew", command, ct);

    Task<Result<SocialAccount>> ISocialAccountStore.MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct) =>
        SendAsync<SocialAccount>(null, HttpMethod.Post, $"repo/repurposing/sender/accounts/{accountId}/needs-reconnect", command, ct);

    // ----- A sign-in's offer, held while the person chooses -----

    Task<Result<HeldConnectChoice>> IConnectChoiceStore.HoldAsync(Guid tenantId, HoldConnectChoiceCommand command, CancellationToken ct) =>
        SendAsync<HeldConnectChoice>(tenantId, HttpMethod.Post, "repo/repurposing/connect-choices", command, ct);

    Task<Result<HeldConnectChoice>> IConnectChoiceStore.GetAsync(Guid tenantId, Guid choiceId, CancellationToken ct) =>
        SendAsync<HeldConnectChoice>(tenantId, HttpMethod.Get, $"repo/repurposing/connect-choices/{choiceId}", null, ct);

    Task<Result<HeldConnectChoice>> IConnectChoiceStore.TakeAsync(Guid tenantId, Guid choiceId, CancellationToken ct) =>
        SendAsync<HeldConnectChoice>(tenantId, HttpMethod.Post, $"repo/repurposing/connect-choices/{choiceId}/take", null, ct);

    // ----- Transport -----

    private async Task<Result<T>> SendAsync<T>(Guid? tenantId, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (tenantId is { } tenant)
            {
                if (tenant == Guid.Empty) return Result<T>.Failure("A tenant is required.", RepurposingFailureCodes.InvalidRequest);
                request.Headers.Add(TenantHeader, tenant.ToString());
            }
            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");

            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            return await ReadAsync<T>(response, method, path, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "GeekRepository unreachable for {Method} {Path}.", method.Method, Route(path));
            return Unavailable<T>("GeekRepository could not be reached.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogError("GeekRepository timed out for {Method} {Path}.", method.Method, Route(path));
            return Unavailable<T>("GeekRepository did not answer in time.");
        }
    }

    private async Task<Result<T>> ReadAsync<T>(HttpResponseMessage response, HttpMethod method, string path, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var refusal = await ReadRefusalAsync(response, ct).ConfigureAwait(false);
            var named = refusal is not null && response.StatusCode switch
            {
                HttpStatusCode.BadRequest => refusal.Code == RepurposingFailureCodes.InvalidRequest,
                HttpStatusCode.NotFound => refusal.Code == RepurposingFailureCodes.NotFound,
                HttpStatusCode.Conflict => refusal.Code is RepurposingFailureCodes.Conflict or RepurposingFailureCodes.LockLost,
                _ => false,
            };
            if (named) return Result<T>.Failure(refusal!.Message, refusal.Code);

            // A 404 with no refusal is a route GeekRepository does not have, not a missing row; a 5xx is a fault it did not name.
            logger.LogError("GeekRepository answered {Status} ({Code}) for {Method} {Path}.",
                (int)response.StatusCode, refusal?.Code ?? "no refusal", method.Method, Route(path));
            return Unavailable<T>($"GeekRepository answered {(int)response.StatusCode}.");
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOpts, ct).ConfigureAwait(false);
            if (value is not null) return Result<T>.Success(value);

            logger.LogError("GeekRepository answered an empty body for {Method} {Path}.", method.Method, Route(path));
            return Unavailable<T>("GeekRepository answered an empty body.");
        }
        catch (JsonException)
        {
            logger.LogError("GeekRepository answered a body that did not parse for {Method} {Path}.", method.Method, Route(path));
            return Unavailable<T>("GeekRepository answered a body that did not parse.");
        }
    }

    /// <summary>GeekRepository's refusal (<c>{ code, message }</c>), or null when the body is empty or is not one.</summary>
    private static async Task<Refusal?> ReadRefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
        if (text.Length == 0) return null;
        try
        {
            var refusal = JsonSerializer.Deserialize<Refusal>(text, JsonOpts);
            if (refusal is null || string.IsNullOrWhiteSpace(refusal.Code) || string.IsNullOrWhiteSpace(refusal.Message)) return null;
            var message = refusal.Message.Trim();
            return refusal with { Message = message.Length <= MessageLimit ? message : message[..MessageLimit] };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Result<IReadOnlyList<T>> AsReadOnly<T>(Result<List<T>> result) =>
        result.IsSuccess
            ? Result<IReadOnlyList<T>>.Success(result.Value!)
            : Result<IReadOnlyList<T>>.Failure(result.Error ?? "The list failed.", result.ErrorCode ?? RepurposingFailureCodes.StoreUnavailable);

    private static Result<T> Unavailable<T>(string message) => Result<T>.Failure(message, RepurposingFailureCodes.StoreUnavailable);

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The route without its query string.</summary>
    private static string Route(string path)
    {
        var query = path.IndexOf('?', StringComparison.Ordinal);
        return query < 0 ? path : path[..query];
    }

    private sealed record Refusal(string Code, string Message);
}
