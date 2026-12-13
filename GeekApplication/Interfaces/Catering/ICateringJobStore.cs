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

    /// <summary>Mints a 256-bit token for the current draft and revokes any earlier link for that version.</summary>
    Task<Result<CateringProposalLink>> SendProposalLinkAsync(Guid leadId, CancellationToken ct = default);

    /// <summary>Gives a quote its Geek-Accounting customer and contact, and clears the lead's copy of the guest's details.</summary>
    Task<Result<CateringQuote>> AttachCustomerAsync(Guid leadId, AttachCateringCustomerCommand command, CancellationToken ct = default);

    Task<Result<CateringPublicProposal>> OpenProposalAsync(string token, CancellationToken ct = default);

    /// <summary><paramref name="bookingVersion"/> is the booking xmin. A stale value returns the current proposal.</summary>
    Task<CateringAcceptWrite> AcceptProposalAsync(string token, uint bookingVersion, CancellationToken ct = default);
}
