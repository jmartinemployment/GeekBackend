using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>repo/catering jobs and quotes. A 409 keeps the current row. Anything else unexpected is store_unavailable.</summary>
public sealed class HttpCateringJobStore(HttpClient http, ILogger<HttpCateringJobStore> logger) : ICateringJobStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public Task<Result<IReadOnlyList<CateringJobSummary>>> ListJobsAsync(string? status, string? channel, string? q = null, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(q)) query.Add($"q={Uri.EscapeDataString(q)}");
        if (!string.IsNullOrWhiteSpace(status)) query.Add($"status={Uri.EscapeDataString(status)}");
        if (!string.IsNullOrWhiteSpace(channel)) query.Add($"channel={Uri.EscapeDataString(channel)}");
        var path = query.Count == 0 ? "repo/catering/jobs" : $"repo/catering/jobs?{string.Join('&', query)}";
        return SendList<CateringJobSummary>(HttpMethod.Get, path, null, null, ct);
    }

    public Task<Result<CateringJob>> GetJobAsync(Guid id, CancellationToken ct = default) =>
        Send<CateringJob>(HttpMethod.Get, $"repo/catering/jobs/{id}", null, null, ct);

    public Task<Result<CateringJob>> CreatePhoneJobAsync(CateringEventCommand command, CancellationToken ct = default) =>
        Send<CateringJob>(HttpMethod.Post, "repo/catering/jobs", command, null, ct);

    public Task<Result<CateringJob>> CreateStorefrontJobAsync(CateringEventCommand command, CancellationToken ct = default) =>
        Send<CateringJob>(HttpMethod.Post, "repo/catering/jobs/storefront", command, null, ct);

    public Task<Result<IReadOnlyList<CateringActionRow>>> ActionQueueAsync(Guid? locationId, string? person, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (locationId is Guid id) query.Add($"locationId={id}");
        if (!string.IsNullOrWhiteSpace(person)) query.Add($"person={Uri.EscapeDataString(person)}");
        var path = query.Count == 0 ? "repo/catering/action-queue" : $"repo/catering/action-queue?{string.Join('&', query)}";
        return SendList<CateringActionRow>(HttpMethod.Get, path, null, null, ct);
    }

    public Task<Result<CateringJob>> AddPartAsync(Guid id, AddCateringPartCommand command, CancellationToken ct = default) =>
        Send<CateringJob>(HttpMethod.Post, $"repo/catering/jobs/{id}/parts", command, null, ct);

    public Task<Result<CateringSchedule>> ScheduleAsync(Guid bookingId, CancellationToken ct = default) =>
        Send<CateringSchedule>(HttpMethod.Get, $"repo/catering/bookings/{bookingId}/schedule", null, null, ct);

    public Task<Result<CateringBookingMoney>> BookingMoneyAsync(Guid bookingId, CancellationToken ct = default) =>
        Send<CateringBookingMoney>(HttpMethod.Get, $"repo/catering/bookings/{bookingId}/money", null, null, ct);

    public Task<Result<CateringBookingMoney>> UpdateBookingAsync(Guid bookingId, UpdateCateringBookingCommand command, CancellationToken ct = default) =>
        Send<CateringBookingMoney>(HttpMethod.Put, $"repo/catering/bookings/{bookingId}", command, null, ct);

    public Task<Result<IReadOnlyList<CateringRevisionEntry>>> HistoryAsync(Guid id, CancellationToken ct = default) =>
        SendList<CateringRevisionEntry>(HttpMethod.Get, $"repo/catering/jobs/{id}/history", null, null, ct);

    public Task<Result<CateringSlotDay>> SlotsAsync(CateringSlotQuery query, CancellationToken ct = default) =>
        Send<CateringSlotDay>(HttpMethod.Post, "repo/catering/slots", query, null, ct);

    public Task<Result<CateringCapacity>> CapacityAsync(Guid locationId, DateOnly day, CancellationToken ct = default) =>
        Send<CateringCapacity>(HttpMethod.Get, $"repo/catering/capacity?locationId={locationId}&date={day:yyyy-MM-dd}", null, null, ct);

    public Task<Result<CateringLastOrder>> LastOrderAsync(string customerId, CancellationToken ct = default) =>
        Send<CateringLastOrder>(HttpMethod.Get, $"repo/catering/customers/{Uri.EscapeDataString(customerId)}/last-order", null, null, ct);

    public Task<CateringJobWrite> UpdateJobAsync(Guid id, uint version, UpdateCateringJobCommand command, CancellationToken ct = default) =>
        SendWrite<CateringJob, CateringJobWrite>(HttpMethod.Put, $"repo/catering/jobs/{id}", command, version, CateringJobWrite.Ok, CateringJobWrite.Stale, CateringJobWrite.Fail, ct);

    public Task<CateringJobWrite> CancelJobAsync(Guid id, uint version, string? reason, CancellationToken ct = default) =>
        SendWrite<CateringJob, CateringJobWrite>(
            HttpMethod.Post,
            $"repo/catering/jobs/{id}/cancel",
            new CancelCateringJobCommand(reason ?? ""),
            version,
            CateringJobWrite.Ok,
            CateringJobWrite.Stale,
            CateringJobWrite.Fail,
            ct);

    public Task<Result<CateringStorefrontOrder>> PlaceStorefrontOrderAsync(CateringStorefrontPlaceCommand command, CancellationToken ct = default) =>
        Send<CateringStorefrontOrder>(HttpMethod.Post, "repo/catering/storefront/orders", command, null, ct);

    public Task<Result<CateringStorefrontOrder>> ConfirmStorefrontPaymentAsync(Guid id, CancellationToken ct = default) =>
        Send<CateringStorefrontOrder>(HttpMethod.Post, $"repo/catering/storefront/orders/{id}/confirm", null, null, ct);

    public Task<CateringJobWrite> AcceptStorefrontAsync(Guid id, uint version, CancellationToken ct = default) =>
        SendWrite<CateringJob, CateringJobWrite>(HttpMethod.Post, $"repo/catering/jobs/{id}/accept", null, version,
            CateringJobWrite.Ok, CateringJobWrite.Stale, CateringJobWrite.Fail, ct);

    public Task<CateringJobWrite> DeclineStorefrontAsync(Guid id, uint version, string? reason, CancellationToken ct = default) =>
        SendWrite<CateringJob, CateringJobWrite>(HttpMethod.Post, $"repo/catering/jobs/{id}/decline", new CancelCateringJobCommand(reason ?? ""), version,
            CateringJobWrite.Ok, CateringJobWrite.Stale, CateringJobWrite.Fail, ct);

    public Task<Result<CateringGuestOrderView>> GuestOrderAsync(string token, CancellationToken ct = default) =>
        Send<CateringGuestOrderView>(HttpMethod.Get, $"repo/catering/storefront/orders/by-token/{Uri.EscapeDataString(token)}", null, null, ct);

    public Task<Result<CateringHouseCode>> IssueHouseCodeAsync(CateringHouseCodeRequest request, CancellationToken ct = default) =>
        Send<CateringHouseCode>(HttpMethod.Post, "repo/catering/storefront/house-codes", request, null, ct);

    public Task<Result<CateringHouseAccount>> VerifyHouseCodeAsync(CateringHouseCodeCheck check, CancellationToken ct = default) =>
        Send<CateringHouseAccount>(HttpMethod.Post, "repo/catering/storefront/house-codes/verify", check, null, ct);

    public Task<CateringJobWrite> MoveJobAsync(Guid id, uint version, string status, CancellationToken ct = default) =>
        SendWrite<CateringJob, CateringJobWrite>(
            HttpMethod.Post,
            $"repo/catering/jobs/{id}/production",
            new MoveCateringJobCommand(status),
            version,
            CateringJobWrite.Ok,
            CateringJobWrite.Stale,
            CateringJobWrite.Fail,
            ct);

    public Task<Result<IReadOnlyList<CateringQuoteSummary>>> ListQuotesAsync(CancellationToken ct = default) =>
        SendList<CateringQuoteSummary>(HttpMethod.Get, "repo/catering/quotes", null, null, ct);

    public Task<Result<CateringQuote>> GetQuoteAsync(Guid leadId, CancellationToken ct = default) =>
        Send<CateringQuote>(HttpMethod.Get, $"repo/catering/quotes/{leadId}", null, null, ct);

    public Task<Result<CateringQuote>> CreateQuoteAsync(CateringEventCommand command, CancellationToken ct = default) =>
        Send<CateringQuote>(HttpMethod.Post, "repo/catering/quotes", command, null, ct);

    public Task<Result<CateringQuote>> RequestQuoteAsync(CateringQuoteRequestCommand command, CancellationToken ct = default) =>
        Send<CateringQuote>(HttpMethod.Post, "repo/catering/quote-requests", command, null, ct);

    public Task<CateringQuoteWrite> ReviseQuoteAsync(Guid leadId, uint version, CateringEventCommand command, CancellationToken ct = default) =>
        SendWrite<CateringQuote, CateringQuoteWrite>(HttpMethod.Post, $"repo/catering/quotes/{leadId}/versions", command, version, CateringQuoteWrite.Ok, CateringQuoteWrite.Stale, CateringQuoteWrite.Fail, ct);

    public async Task<CateringConfirmWrite> ConfirmQuoteAsync(Guid leadId, uint version, CancellationToken ct = default)
    {
        var response = await SendRaw(HttpMethod.Post, $"repo/catering/quotes/{leadId}/confirm", null, version, ct);
        if (response.Error is not null)
            return CateringConfirmWrite.Fail(response.Error, response.Code ?? CateringFailureCodes.StoreUnavailable);
        if (response.Status == HttpStatusCode.Conflict)
        {
            return TryDeserialize<CateringQuote>(response.Body, out var quote) && quote is not null
                ? CateringConfirmWrite.Stale(quote)
                : CateringConfirmWrite.Fail("The quote changed. Reload it and try again.", CateringFailureCodes.Conflict);
        }
        return TryDeserialize<CateringJob>(response.Body, out var job) && job is not null
            ? CateringConfirmWrite.Ok(job)
            : CateringConfirmWrite.Fail("GeekRepository answered a body that did not parse.", CateringFailureCodes.StoreUnavailable);
    }

    public Task<Result<CateringProposalLink>> SendProposalLinkAsync(Guid leadId, CateringSendOfferCommand? offer = null, CancellationToken ct = default) =>
        Send<CateringProposalLink>(HttpMethod.Post, $"repo/catering/quotes/{leadId}/links", offer ?? new CateringSendOfferCommand(), null, ct);

    public Task<Result<CateringQuote>> AttachCustomerAsync(Guid leadId, AttachCateringCustomerCommand command, CancellationToken ct = default) =>
        Send<CateringQuote>(HttpMethod.Put, $"repo/catering/quotes/{leadId}/customer", command, null, ct);

    public Task<Result<CateringProposalPageView>> OpenProposalAsync(string token, CancellationToken ct = default) =>
        Send<CateringProposalPageView>(HttpMethod.Post, "repo/catering/proposals/open", new CateringOpenCommand(token), null, ct);

    public Task<Result<CateringProposalPageView>> PreviewProposalAsync(Guid leadId, IReadOnlyList<Guid>? versionIds, CancellationToken ct = default)
    {
        var query = versionIds is { Count: > 0 } ? "?" + string.Join('&', versionIds.Select(id => $"versions={id}")) : "";
        return Send<CateringProposalPageView>(HttpMethod.Get, $"repo/catering/quotes/{leadId}/preview{query}", null, null, ct);
    }

    public async Task<CateringProposalAcceptWrite> AcceptProposalAsync(CateringProposalAcceptCommand command, CancellationToken ct = default)
    {
        var response = await SendRaw(HttpMethod.Post, "repo/catering/proposals/accept", command, null, ct);
        if (response.Error is not null)
            return CateringProposalAcceptWrite.Fail(response.Error, response.Code ?? CateringFailureCodes.StoreUnavailable);
        if (response.Status == HttpStatusCode.Conflict)
        {
            return TryDeserialize<CateringProposalPageView>(response.Body, out var current) && current is not null
                ? CateringProposalAcceptWrite.Stale(current)
                : CateringProposalAcceptWrite.Fail("This proposal changed while you were reading it.", CateringFailureCodes.Conflict);
        }
        return TryDeserialize<CateringProposalAccepted>(response.Body, out var accepted) && accepted is not null
            ? CateringProposalAcceptWrite.Ok(accepted)
            : CateringProposalAcceptWrite.Fail("GeekRepository answered a body that did not parse.", CateringFailureCodes.StoreUnavailable);
    }

    public Task<Result<CateringProposalSettled>> SettleProposalDepositAsync(Guid fulfillmentId, bool paid, CancellationToken ct = default) =>
        Send<CateringProposalSettled>(HttpMethod.Post, $"repo/catering/proposals/deposits/{fulfillmentId}?paid={(paid ? "true" : "false")}", null, null, ct);

    public Task<Result<CateringProposalPrice>> PriceProposalAsync(CateringProposalPriceCommand command, CancellationToken ct = default) =>
        Send<CateringProposalPrice>(HttpMethod.Post, "repo/catering/proposals/price", command, null, ct);

    public Task<Result<CateringChangeRequest>> RequestProposalChangeAsync(CateringChangeRequestCommand command, CancellationToken ct = default) =>
        Send<CateringChangeRequest>(HttpMethod.Post, "repo/catering/proposals/changes", command, null, ct);

    public Task<Result<CateringProposal>> ProposalVersionAsync(Guid versionId, CancellationToken ct = default) =>
        Send<CateringProposal>(HttpMethod.Get, $"repo/catering/proposal-versions/{versionId}", null, null, ct);

    public Task<Result<bool>> MarkProposalEmailedAsync(Guid linkId, string to, CancellationToken ct = default) =>
        Send<bool>(HttpMethod.Put, $"repo/catering/proposal-links/{linkId}/emailed", new { to }, null, ct);

    public Task<Result<CateringQuoteLists>> QuoteListsAsync(CancellationToken ct = default) =>
        Send<CateringQuoteLists>(HttpMethod.Get, "repo/catering/quotes/lists", null, null, ct);

    public Task<Result<CateringQuoteLists>> UpdateQuoteListsAsync(UpdateCateringQuoteListsCommand command, CancellationToken ct = default) =>
        Send<CateringQuoteLists>(HttpMethod.Put, "repo/catering/quotes/lists", command, null, ct);

    public Task<Result<CateringQuote>> MarkQuoteContactedAsync(Guid leadId, CateringActor actor, CancellationToken ct = default) =>
        Send<CateringQuote>(HttpMethod.Post, $"repo/catering/quotes/{leadId}/contacted", actor, null, ct);

    public Task<Result<CateringQuote>> MarkQuoteLostAsync(Guid leadId, CateringMarkLostCommand command, CateringActor actor, CancellationToken ct = default) =>
        Send<CateringQuote>(HttpMethod.Post, $"repo/catering/quotes/{leadId}/lost",
            new { reason = command.Reason, note = command.Note, userId = actor.UserId, name = actor.Name }, null, ct);

    public Task<Result<CateringQuote>> ReopenQuoteAsync(Guid leadId, CateringActor actor, CancellationToken ct = default) =>
        Send<CateringQuote>(HttpMethod.Post, $"repo/catering/quotes/{leadId}/reopen", actor, null, ct);

    public Task<Result<CateringQuote>> SetQuoteFollowUpAsync(Guid leadId, CateringFollowUpCommand command, CancellationToken ct = default) =>
        Send<CateringQuote>(HttpMethod.Put, $"repo/catering/quotes/{leadId}/follow-up", command, null, ct);

    public Task<Result<CateringQuote>> LogQuoteActivityAsync(Guid leadId, CateringQuoteActivityCommand command, CancellationToken ct = default) =>
        Send<CateringQuote>(HttpMethod.Post, $"repo/catering/quotes/{leadId}/activity", command, null, ct);

    public Task<Result<CateringQuote>> DuplicateQuoteAsync(Guid leadId, CancellationToken ct = default) =>
        Send<CateringQuote>(HttpMethod.Post, $"repo/catering/quotes/{leadId}/duplicate", null, null, ct);

    public Task<Result<CateringPerson>> SeePersonAsync(CateringPersonCommand command, CancellationToken ct = default) =>
        Send<CateringPerson>(HttpMethod.Put, "repo/catering/people/me", command, null, ct);

    public Task<Result<IReadOnlyList<CateringPerson>>> ListPeopleAsync(CancellationToken ct = default) =>
        SendList<CateringPerson>(HttpMethod.Get, "repo/catering/people", null, null, ct);

    public Task<Result<IReadOnlyList<CateringTask>>> ListTasksAsync(string subjectKind, string subjectId, CancellationToken ct = default) =>
        SendList<CateringTask>(HttpMethod.Get,
            $"repo/catering/tasks?subjectKind={Uri.EscapeDataString(subjectKind)}&subjectId={Uri.EscapeDataString(subjectId)}", null, null, ct);

    public Task<Result<IReadOnlyList<CateringTask>>> MyTasksAsync(string userId, DateOnly through, CancellationToken ct = default) =>
        SendList<CateringTask>(HttpMethod.Get,
            $"repo/catering/tasks/mine?userId={Uri.EscapeDataString(userId)}&through={through.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}",
            null, null, ct);

    public Task<Result<CateringTask>> AddTaskAsync(CateringAddTaskCommand command, CancellationToken ct = default) =>
        Send<CateringTask>(HttpMethod.Post, "repo/catering/tasks", command, null, ct);

    public Task<Result<CateringTask>> SetTaskDoneAsync(Guid id, bool done, string userId, CancellationToken ct = default) =>
        Send<CateringTask>(HttpMethod.Put, $"repo/catering/tasks/{id}/done", new { done, userId }, null, ct);

    public Task<Result<CateringCalendar>> CalendarAsync(Guid locationId, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        Send<CateringCalendar>(HttpMethod.Get,
            $"repo/catering/calendar?locationId={locationId}&from={from.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}&to={to.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}",
            null, null, ct);

    public Task<Result<IReadOnlyList<CateringRoom>>> ListRoomsAsync(Guid? locationId, CancellationToken ct = default) =>
        SendList<CateringRoom>(HttpMethod.Get, locationId is Guid id ? $"repo/catering/rooms?locationId={id}" : "repo/catering/rooms", null, null, ct);

    public Task<Result<CateringRoom>> SaveRoomAsync(Guid? id, SaveCateringRoomCommand command, CancellationToken ct = default) =>
        id is Guid roomId
            ? Send<CateringRoom>(HttpMethod.Put, $"repo/catering/rooms/{roomId}", command, null, ct)
            : Send<CateringRoom>(HttpMethod.Post, "repo/catering/rooms", command, null, ct);

    public Task<Result<IReadOnlyList<CateringRoomChoice>>> RoomChoicesAsync(Guid jobId, CancellationToken ct = default) =>
        SendList<CateringRoomChoice>(HttpMethod.Get, $"repo/catering/jobs/{jobId}/rooms", null, null, ct);

    public Task<CateringJobWrite> SetJobRoomAsync(Guid jobId, uint version, SetCateringJobRoomCommand command, CancellationToken ct = default) =>
        SendWrite<CateringJob, CateringJobWrite>(HttpMethod.Put, $"repo/catering/jobs/{jobId}/room", command, version, CateringJobWrite.Ok, CateringJobWrite.Stale, CateringJobWrite.Fail, ct);

    public Task<Result<CateringPackDefaults>> PackDefaultsAsync(CancellationToken ct = default) =>
        Send<CateringPackDefaults>(HttpMethod.Get, "repo/catering/pack-defaults", null, null, ct);

    public Task<Result<CateringPackDefaults>> UpdatePackDefaultsAsync(CateringPackDefaults command, CancellationToken ct = default) =>
        Send<CateringPackDefaults>(HttpMethod.Put, "repo/catering/pack-defaults", command, null, ct);

    public Task<Result<IReadOnlyList<CateringEquipment>>> SaveItemEquipmentAsync(Guid itemId, SaveCateringEquipmentCommand command, CancellationToken ct = default) =>
        SendList<CateringEquipment>(HttpMethod.Put, $"repo/catering/items/{itemId}/equipment", command, null, ct);

    public Task<Result<CateringPaperFacts>> PaperFactsAsync(Guid jobId, CancellationToken ct = default) =>
        Send<CateringPaperFacts>(HttpMethod.Get, $"repo/catering/jobs/{jobId}/paper-facts", null, null, ct);

    public Task<Result<IReadOnlyList<CateringAccountStats>>> AccountStatsAsync(CancellationToken ct = default) =>
        SendList<CateringAccountStats>(HttpMethod.Get, "repo/catering/accounts/stats", null, null, ct);

    public Task<Result<IReadOnlyList<CateringJobSummary>>> CustomerJobsAsync(string customerId, CancellationToken ct = default) =>
        SendList<CateringJobSummary>(HttpMethod.Get, $"repo/catering/customers/{Uri.EscapeDataString(customerId)}/jobs", null, null, ct);

    public Task<Result<CateringJob>> ReorderAsync(Guid jobId, CateringReorderCommand command, CancellationToken ct = default) =>
        Send<CateringJob>(HttpMethod.Post, $"repo/catering/jobs/{jobId}/reorder", command, null, ct);

    public Task<Result<IReadOnlyList<CateringStandingOrder>>> ListStandingOrdersAsync(string customerId, CancellationToken ct = default) =>
        SendList<CateringStandingOrder>(HttpMethod.Get, $"repo/catering/customers/{Uri.EscapeDataString(customerId)}/standing-orders", null, null, ct);

    public Task<Result<CateringStandingOrder>> SaveStandingOrderAsync(Guid? id, SaveCateringStandingOrderCommand command, string? by, CancellationToken ct = default) =>
        id is Guid standingId
            ? Send<CateringStandingOrder>(HttpMethod.Put, $"repo/catering/standing-orders/{standingId}", new { command, by }, null, ct)
            : Send<CateringStandingOrder>(HttpMethod.Post, "repo/catering/standing-orders", new { command, by }, null, ct);

    public Task<Result<CateringReport>> ReportAsync(CateringReportQuery query, CancellationToken ct = default) =>
        Send<CateringReport>(HttpMethod.Post, "repo/catering/reports", query, null, ct);

    public Task<Result<CateringClientLogin>> ClientLoginAsync(string userId, CancellationToken ct = default) =>
        Send<CateringClientLogin>(HttpMethod.Get, $"repo/catering/clients/{Uri.EscapeDataString(userId)}", null, null, ct);

    public Task<Result<CateringClientRoster>> ClientRosterAsync(CancellationToken ct = default) =>
        Send<CateringClientRoster>(HttpMethod.Get, "repo/catering/clients", null, null, ct);

    public Task<Result<CateringClientJoinResult>> JoinClientAsync(CateringClientJoinCommand command, CancellationToken ct = default) =>
        Send<CateringClientJoinResult>(HttpMethod.Post, "repo/catering/clients/join", command, null, ct);

    public Task<Result<CateringClientLogin>> DecideClientAsync(string userId, CateringClientDecisionCommand command, CancellationToken ct = default) =>
        Send<CateringClientLogin>(HttpMethod.Post, $"repo/catering/clients/{Uri.EscapeDataString(userId)}/decision", command, null, ct);

    public Task<Result<CateringClientInvite>> InviteClientAsync(CateringClientInviteCommand command, CancellationToken ct = default) =>
        Send<CateringClientInvite>(HttpMethod.Post, "repo/catering/clients/invites", command, null, ct);

    public Task<Result<bool>> RevokeClientInviteAsync(Guid id, CancellationToken ct = default) =>
        Send<bool>(HttpMethod.Delete, $"repo/catering/clients/invites/{id}", null, null, ct);

    private async Task<Result<T>> Send<T>(HttpMethod method, string path, object? body, uint? version, CancellationToken ct)
    {
        var response = await SendRaw(method, path, body, version, ct);
        if (response.Error is not null)
            return Result<T>.Failure(response.Error, response.Code ?? CateringFailureCodes.StoreUnavailable);
        if (!TryDeserialize<T>(response.Body, out var value) || value is null)
            return Result<T>.Failure("GeekRepository answered a body that did not parse.", CateringFailureCodes.StoreUnavailable);
        return Result<T>.Success(value);
    }

    private async Task<Result<IReadOnlyList<T>>> SendList<T>(HttpMethod method, string path, object? body, uint? version, CancellationToken ct)
    {
        var result = await Send<List<T>>(method, path, body, version, ct);
        return result.IsSuccess
            ? Result<IReadOnlyList<T>>.Success(result.Value!)
            : Result<IReadOnlyList<T>>.Failure(result.Error ?? "The list failed.", result.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    private async Task<TWrite> SendWrite<TBody, TWrite>(
        HttpMethod method,
        string path,
        object? body,
        uint version,
        Func<TBody, TWrite> ok,
        Func<TBody, TWrite> stale,
        Func<string, string, TWrite> fail,
        CancellationToken ct)
    {
        var response = await SendRaw(method, path, body, version, ct);
        if (response.Error is not null)
            return fail(response.Error, response.Code ?? CateringFailureCodes.StoreUnavailable);
        if (!TryDeserialize<TBody>(response.Body, out var parsed) || parsed is null)
            return fail("GeekRepository answered a body that did not parse.", CateringFailureCodes.StoreUnavailable);
        return response.Status == HttpStatusCode.Conflict ? stale(parsed) : ok(parsed);
    }

    private async Task<Raw> SendRaw(HttpMethod method, string path, object? body, uint? version, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (version is { } match)
                request.Headers.TryAddWithoutValidation("If-Match", $"\"{match.ToString(CultureInfo.InvariantCulture)}\"");
            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Conflict)
                return new Raw(response.StatusCode, text, null, null);
            var code = response.StatusCode switch
            {
                HttpStatusCode.NotFound => CateringFailureCodes.NotFound,
                HttpStatusCode.BadRequest => CateringFailureCodes.InvalidRequest,
                _ => CateringFailureCodes.StoreUnavailable,
            };
            if (code == CateringFailureCodes.StoreUnavailable)
                logger.LogError("GeekRepository answered {Status} for {Method} {Path}.", (int)response.StatusCode, method.Method, path);
            var message = string.IsNullOrWhiteSpace(text) ? "GeekRepository refused the request." : text.Trim();
            if (message.Length > 300) message = message[..300];
            return new Raw(response.StatusCode, text, message, code);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "GeekRepository unreachable for {Method} {Path}.", method.Method, path);
            return new Raw(0, "", "GeekRepository unreachable.", CateringFailureCodes.StoreUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogError("GeekRepository timed out for {Method} {Path}.", method.Method, path);
            return new Raw(0, "", "GeekRepository timed out.", CateringFailureCodes.StoreUnavailable);
        }
    }

    private static bool TryDeserialize<T>(string text, out T? value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            value = JsonSerializer.Deserialize<T>(text, JsonOpts);
            return value is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record Raw(HttpStatusCode Status, string Body, string? Error, string? Code);
}
