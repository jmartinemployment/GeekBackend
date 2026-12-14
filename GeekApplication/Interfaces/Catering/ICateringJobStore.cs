using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>
/// Phone orders and quotes. A quote is a lead plus a draft proposal and has no fulfillment until it is confirmed.
/// GeekRepository implements this. GeekAPI is the only caller.
/// </summary>
public interface ICateringJobStore
{
    /// <summary><paramref name="q"/> (Sprint 2.7) matches the customer, the contact, the venue or the start of the job id.</summary>
    Task<Result<IReadOnlyList<CateringJobSummary>>> ListJobsAsync(string? status, string? channel, string? q = null, CancellationToken ct = default);

    Task<Result<CateringJob>> GetJobAsync(Guid id, CancellationToken ct = default);

    Task<Result<CateringJob>> CreatePhoneJobAsync(CateringEventCommand command, CancellationToken ct = default);

    /// <summary>A guest checkout. Same fulfillment as a phone order, with channel storefront, and no account required.</summary>
    Task<Result<CateringJob>> CreateStorefrontJobAsync(CateringEventCommand command, CancellationToken ct = default);

    /// <summary>Today's "Needs action" queue for a location (null: every location) and person, by due time (Sprint 3.7).</summary>
    Task<Result<IReadOnlyList<CateringActionRow>>> ActionQueueAsync(Guid? locationId, string? person, CancellationToken ct = default);

    /// <summary>"Add a part" (Sprint 3.5): the next fulfillment on the job's booking.</summary>
    Task<Result<CateringJob>> AddPartAsync(Guid id, AddCateringPartCommand command, CancellationToken ct = default);

    /// <summary>The booking's payment schedule with each installment's paid amount and state (Sprint 4.3).</summary>
    Task<Result<CateringSchedule>> ScheduleAsync(Guid bookingId, CancellationToken ct = default);

    /// <summary>The whole booking's money across its parts (Sprint 3.5).</summary>
    Task<Result<CateringBookingMoney>> BookingMoneyAsync(Guid bookingId, CancellationToken ct = default);

    /// <summary>Whether the client sees a subtotal per part (Sprint 3.5).</summary>
    Task<Result<CateringBookingMoney>> UpdateBookingAsync(Guid bookingId, UpdateCateringBookingCommand command, CancellationToken ct = default);

    /// <summary>Cancel with a reason (Sprint 3.2); the cancellation is a revision that keeps the reason.</summary>
    Task<CateringJobWrite> CancelJobAsync(Guid id, uint version, string? reason, CancellationToken ct = default);

    /// <summary>A job's revisions, newest first, with author and field changes (Sprint 3.1).</summary>
    Task<Result<IReadOnlyList<CateringRevisionEntry>>> HistoryAsync(Guid id, CancellationToken ct = default);

    /// <summary>Guests and jobs due on a location's local day, against its caps (Sprint 2.6).</summary>
    Task<Result<CateringCapacity>> CapacityAsync(Guid locationId, DateOnly day, CancellationToken ct = default);

    /// <summary>Sprint 5.6: places a storefront order, held for payment or settled at once; Full (no job) when its slot filled first.</summary>
    Task<Result<CateringStorefrontOrder>> PlaceStorefrontOrderAsync(CateringStorefrontPlaceCommand command, CancellationToken ct = default);

    /// <summary>Sprint 5.6: the payment was captured; confirm or wait, or Full when a released hold's slot filled meanwhile.</summary>
    Task<Result<CateringStorefrontOrder>> ConfirmStorefrontPaymentAsync(Guid id, CancellationToken ct = default);

    /// <summary>Sprint 5.7: accept or decline a storefront order waiting over the auto-accept limit.</summary>
    Task<CateringJobWrite> AcceptStorefrontAsync(Guid id, uint version, CancellationToken ct = default);

    Task<CateringJobWrite> DeclineStorefrontAsync(Guid id, uint version, string? reason, CancellationToken ct = default);

    /// <summary>Sprint 5.6: the guest's view of an order by its link.</summary>
    Task<Result<CateringGuestOrderView>> GuestOrderAsync(string token, CancellationToken ct = default);

    /// <summary>Sprint 5.6: a code for the house account with this email, and checking it.</summary>
    Task<Result<CateringHouseCode>> IssueHouseCodeAsync(CateringHouseCodeRequest request, CancellationToken ct = default);

    Task<Result<CateringHouseAccount>> VerifyHouseCodeAsync(CateringHouseCodeCheck check, CancellationToken ct = default);

    /// <summary>The storefront's slots on a local day (Sprint 5.2), each open or closed with its reason.</summary>
    Task<Result<CateringSlotDay>> SlotsAsync(CateringSlotQuery query, CancellationToken ct = default);

    /// <summary>A Geek-Accounting customer's most recent order and their order count, for "Reorder" (Sprint 2.6). NotFound when none.</summary>
    Task<Result<CateringLastOrder>> LastOrderAsync(string customerId, CancellationToken ct = default);

    Task<CateringJobWrite> UpdateJobAsync(Guid id, uint version, UpdateCateringJobCommand command, CancellationToken ct = default);

    /// <summary>Confirmed to in production, or in production to out for delivery. The revision stays.</summary>
    Task<CateringJobWrite> MoveJobAsync(Guid id, uint version, string status, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringQuoteSummary>>> ListQuotesAsync(CancellationToken ct = default);

    Task<Result<CateringQuote>> GetQuoteAsync(Guid leadId, CancellationToken ct = default);

    Task<Result<CateringQuote>> CreateQuoteAsync(CateringEventCommand command, CancellationToken ct = default);

    /// <summary>A short quote request from /quote (1.5): a lead with the guest's answers and an empty draft.</summary>
    Task<Result<CateringQuote>> RequestQuoteAsync(CateringQuoteRequestCommand command, CancellationToken ct = default);

    Task<CateringQuoteWrite> ReviseQuoteAsync(Guid leadId, uint version, CateringEventCommand command, CancellationToken ct = default);

    /// <summary>Turns the current draft into a fulfillment. The lead stays off the default jobs board until this succeeds.</summary>
    Task<CateringConfirmWrite> ConfirmQuoteAsync(Guid leadId, uint version, CancellationToken ct = default);

    /// <summary>
    /// Sprint 6.5 and 6.6: offers the draft, or two or three versions together, on a new 256-bit link with its expiry and the day
    /// choices close. Earlier links of the booking are revoked, open offers superseded, and open change requests answered.
    /// </summary>
    Task<Result<CateringProposalLink>> SendProposalLinkAsync(Guid leadId, CateringSendOfferCommand? offer = null, CancellationToken ct = default);

    /// <summary>Gives a quote its Geek-Accounting customer and contact, and clears the lead's copy of the guest's details.</summary>
    Task<Result<CateringQuote>> AttachCustomerAsync(Guid leadId, AttachCateringCustomerCommand command, CancellationToken ct = default);

    /// <summary>The page behind a link (Sprint 6.5); its first open is recorded and answered with FirstView (6.1).</summary>
    Task<Result<CateringProposalPageView>> OpenProposalAsync(string token, CancellationToken ct = default);

    /// <summary>Staff preview (6.7) of the draft, or of the versions to offer together. Never recorded.</summary>
    Task<Result<CateringProposalPageView>> PreviewProposalAsync(Guid leadId, IReadOnlyList<Guid>? versionIds, CancellationToken ct = default);

    /// <summary>
    /// Accept (6.2, 6.3): the option, typed name, tick, picks and gratuity. The command's booking version is the booking xmin the page
    /// was read at; a stale one, or a page that changed, answers the current page.
    /// </summary>
    Task<CateringProposalAcceptWrite> AcceptProposalAsync(CateringProposalAcceptCommand command, CancellationToken ct = default);

    /// <summary>The deposit due on acceptance was paid (confirms the booking) or failed (Today shows it) (6.9).</summary>
    Task<Result<CateringProposalSettled>> SettleProposalDepositAsync(Guid fulfillmentId, bool paid, CancellationToken ct = default);

    /// <summary>The total as the client picks (6.2), by the same rules Accept applies.</summary>
    Task<Result<CateringProposalPrice>> PriceProposalAsync(CateringProposalPriceCommand command, CancellationToken ct = default);

    /// <summary>Ask for a change (6.4).</summary>
    Task<Result<CateringChangeRequest>> RequestProposalChangeAsync(CateringChangeRequestCommand command, CancellationToken ct = default);

    /// <summary>Any version of a quote by id, for its PDF (6.3).</summary>
    Task<Result<CateringProposal>> ProposalVersionAsync(Guid versionId, CancellationToken ct = default);

    /// <summary>Records where a link was emailed (6.10).</summary>
    Task<Result<bool>> MarkProposalEmailedAsync(Guid linkId, string to, CancellationToken ct = default);

    // Sprint 7: the quote pipeline and tasks.

    /// <summary>The business's lost reasons, lead sources and follow-up days (Settings › Lists).</summary>
    Task<Result<CateringQuoteLists>> QuoteListsAsync(CancellationToken ct = default);

    /// <summary>Saves Settings › Lists (admins): lost reasons, lead sources and follow-up days. Null keeps a field.</summary>
    Task<Result<CateringQuoteLists>> UpdateQuoteListsAsync(UpdateCateringQuoteListsCommand command, CancellationToken ct = default);

    /// <summary>Mark a new quote contacted (7.1).</summary>
    Task<Result<CateringQuote>> MarkQuoteContactedAsync(Guid leadId, CateringActor actor, CancellationToken ct = default);

    /// <summary>Mark a quote lost with a reason from the business's list (7.1); its link stops working.</summary>
    Task<Result<CateringQuote>> MarkQuoteLostAsync(Guid leadId, CateringMarkLostCommand command, CateringActor actor, CancellationToken ct = default);

    /// <summary>Reopen a lost quote.</summary>
    Task<Result<CateringQuote>> ReopenQuoteAsync(Guid leadId, CateringActor actor, CancellationToken ct = default);

    /// <summary>Set or clear the quote's follow-up day (7.4).</summary>
    Task<Result<CateringQuote>> SetQuoteFollowUpAsync(Guid leadId, CateringFollowUpCommand command, CancellationToken ct = default);

    /// <summary>Log a follow-up, a call or a note (7.4); a follow-up or call moves the follow-up day forward (7.7).</summary>
    Task<Result<CateringQuote>> LogQuoteActivityAsync(Guid leadId, CateringQuoteActivityCommand command, CancellationToken ct = default);

    /// <summary>A new quote with the current version copied as its draft (7.4).</summary>
    Task<Result<CateringQuote>> DuplicateQuoteAsync(Guid leadId, CancellationToken ct = default);

    /// <summary>Records the signed-in person (7.5).</summary>
    Task<Result<CateringPerson>> SeePersonAsync(CateringPersonCommand command, CancellationToken ct = default);

    /// <summary>The people of the business a task can be given to (7.5).</summary>
    Task<Result<IReadOnlyList<CateringPerson>>> ListPeopleAsync(CancellationToken ct = default);

    /// <summary>A quote's, job's or account's tasks (7.5).</summary>
    Task<Result<IReadOnlyList<CateringTask>>> ListTasksAsync(string subjectKind, string subjectId, CancellationToken ct = default);

    /// <summary>The person's own open tasks due on or before a day (7.5, My tasks on Today).</summary>
    Task<Result<IReadOnlyList<CateringTask>>> MyTasksAsync(string userId, DateOnly through, CancellationToken ct = default);

    /// <summary>Adds a task (7.5).</summary>
    Task<Result<CateringTask>> AddTaskAsync(CateringAddTaskCommand command, CancellationToken ct = default);

    /// <summary>Ticks a task done, or open again (7.5).</summary>
    Task<Result<CateringTask>> SetTaskDoneAsync(Guid id, bool done, string userId, CancellationToken ct = default);

    /// <summary>The calendar for a location from one local day to another (8.1, 8.2).</summary>
    Task<Result<CateringCalendar>> CalendarAsync(Guid locationId, DateOnly from, DateOnly to, CancellationToken ct = default);

    /// <summary>Every room, or a location's (8.4).</summary>
    Task<Result<IReadOnlyList<CateringRoom>>> ListRoomsAsync(Guid? locationId, CancellationToken ct = default);

    /// <summary>A new room (no id) or a room's changes (8.4).</summary>
    Task<Result<CateringRoom>> SaveRoomAsync(Guid? id, SaveCateringRoomCommand command, CancellationToken ct = default);

    /// <summary>The room picker for a job (8.4).</summary>
    Task<Result<IReadOnlyList<CateringRoomChoice>>> RoomChoicesAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>The room a party-room job holds (8.4).</summary>
    Task<CateringJobWrite> SetJobRoomAsync(Guid jobId, uint version, SetCateringJobRoomCommand command, CancellationToken ct = default);

    /// <summary>What each service style always takes (8.5).</summary>
    Task<Result<CateringPackDefaults>> PackDefaultsAsync(CancellationToken ct = default);

    Task<Result<CateringPackDefaults>> UpdatePackDefaultsAsync(CateringPackDefaults command, CancellationToken ct = default);

    /// <summary>An item's equipment (8.5).</summary>
    Task<Result<IReadOnlyList<CateringEquipment>>> SaveItemEquipmentAsync(Guid itemId, SaveCateringEquipmentCommand command, CancellationToken ct = default);

    /// <summary>What a job's papers need beyond the job (8.5 to 8.8).</summary>
    Task<Result<CateringPaperFacts>> PaperFactsAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>Every account's jobs and spend in 12 months and days since its last order (10.1).</summary>
    Task<Result<IReadOnlyList<CateringAccountStats>>> AccountStatsAsync(CancellationToken ct = default);

    /// <summary>An account's jobs, newest first (10.2).</summary>
    Task<Result<IReadOnlyList<CateringJobSummary>>> CustomerJobsAsync(string customerId, CancellationToken ct = default);

    /// <summary>A job copied to a new deliver-by at revision 1 (10.2).</summary>
    Task<Result<CateringJob>> ReorderAsync(Guid jobId, CateringReorderCommand command, CancellationToken ct = default);

    /// <summary>An account's standing orders (10.3).</summary>
    Task<Result<IReadOnlyList<CateringStandingOrder>>> ListStandingOrdersAsync(string customerId, CancellationToken ct = default);

    /// <summary>A new standing order, or its schedule (10.3).</summary>
    Task<Result<CateringStandingOrder>> SaveStandingOrderAsync(Guid? id, SaveCateringStandingOrderCommand command, string? by, CancellationToken ct = default);

    /// <summary>A report over local days (10.5).</summary>
    Task<Result<CateringReport>> ReportAsync(CateringReportQuery query, CancellationToken ct = default);

    // Clients (the portal).

    /// <summary>The person's sign-in as a client of the active business; NotFound when they have none.</summary>
    Task<Result<CateringClientLogin>> ClientLoginAsync(string userId, CancellationToken ct = default);

    /// <summary>Requests waiting, active clients, and open invitations.</summary>
    Task<Result<CateringClientRoster>> ClientRosterAsync(CancellationToken ct = default);

    /// <summary>The signed-in person joins: active at once with an invitation for their email, otherwise a request that waits.</summary>
    Task<Result<CateringClientJoinResult>> JoinClientAsync(CateringClientJoinCommand command, CancellationToken ct = default);

    /// <summary>Approve with the account, decline, or remove.</summary>
    Task<Result<CateringClientLogin>> DecideClientAsync(string userId, CateringClientDecisionCommand command, CancellationToken ct = default);

    Task<Result<CateringClientInvite>> InviteClientAsync(CateringClientInviteCommand command, CancellationToken ct = default);

    Task<Result<bool>> RevokeClientInviteAsync(Guid id, CancellationToken ct = default);
}
