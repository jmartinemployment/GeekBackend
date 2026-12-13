namespace GeekApplication.Models.Catering;

/// <summary>
/// The states of a proposal link (Sprint 6.5), each with its own page. Locked still accepts, with the choices read-only. Closed is an
/// option's own state on an offer where another option was accepted (6.6).
/// </summary>
public static class CateringProposalLinkStates
{
    public const string Open = "open";
    public const string Locked = "locked";
    public const string Accepted = "accepted";
    public const string Superseded = "superseded";
    public const string Expired = "expired";
    public const string Revoked = "revoked";
    public const string Closed = "closed";
}

/// <summary>How a client accepted (settled 2026-12-13): a typed name today; a drawn signature is reserved for a business setting later.</summary>
public static class CateringAcceptanceMethods
{
    public const string TypedName = "typed_name";
    public const string DrawnSignature = "drawn_signature";
}

/// <summary>What decides a link's state, read from the link, its offer, and the clock.</summary>
public sealed record CateringOfferFacts(bool Revoked, bool Superseded, bool Accepted, DateTime? ExpiresAt, DateTime? ChoicesLockAt);

/// <summary>The rules of the proposal page (Sprint 6). Every refusal is a plain sentence that names no system.</summary>
public static class CateringProposalPage
{
    public const int MaxOptions = 3;
    public const int DefaultExpiryDays = 14;
    public const int MaxGratuityPpm = 500_000;

    /// <summary>The page's state. An accepted offer reads accepted from any of its links; then revoked, superseded, expired, locked, open.</summary>
    public static string State(CateringOfferFacts facts, DateTime now)
    {
        if (facts.Accepted) return CateringProposalLinkStates.Accepted;
        if (facts.Revoked) return CateringProposalLinkStates.Revoked;
        if (facts.Superseded) return CateringProposalLinkStates.Superseded;
        if (facts.ExpiresAt is { } expires && expires <= now) return CateringProposalLinkStates.Expired;
        if (facts.ChoicesLockAt is { } locks && locks <= now) return CateringProposalLinkStates.Locked;
        return CateringProposalLinkStates.Open;
    }

    public static bool CanAccept(string state) => state is CateringProposalLinkStates.Open or CateringProposalLinkStates.Locked;

    public static bool CanChoose(string state) => state == CateringProposalLinkStates.Open;

    /// <summary>A client can ask for a change on any page that is not accepted or revoked: an expired or old link still reaches the business.</summary>
    public static bool CanAskForChange(string state) =>
        state is CateringProposalLinkStates.Open or CateringProposalLinkStates.Locked or CateringProposalLinkStates.Expired or CateringProposalLinkStates.Superseded;

    /// <summary>Why this link cannot be accepted, in the client's words; null when it can.</summary>
    public static string? Refusal(string state) => state switch
    {
        CateringProposalLinkStates.Accepted => "This proposal has already been accepted.",
        CateringProposalLinkStates.Revoked => "This link is no longer active.",
        CateringProposalLinkStates.Superseded => "This link is for an earlier version. Ask for the current proposal.",
        CateringProposalLinkStates.Expired => "This proposal has expired. Ask for a new one.",
        CateringProposalLinkStates.Closed => "Another option on this proposal was accepted.",
        _ => null,
    };

    /// <summary>The words the client ticks.</summary>
    public static string Statement(int versionNumber) => $"I accept version {versionNumber} and its terms";

    /// <summary>
    /// The acceptance itself (6.3): a typed name of 2 to 120 characters and the box ticked for exactly this version. A version number that
    /// is not the one on the page means the page is stale.
    /// </summary>
    public static string? CheckAcceptance(string? name, bool agreed, int statedVersion, int versionNumber)
    {
        var typed = (name ?? "").Trim();
        if (typed.Length is < 2 or > 120) return "Type your full name to accept.";
        if (statedVersion != versionNumber) return "This proposal changed while you were reading it.";
        if (!agreed) return $"Tick \"{Statement(versionNumber)}\" to accept.";
        return null;
    }

    /// <summary>The option labels on one link: A, B, C.</summary>
    public static string Label(int index) => ((char)('A' + index)).ToString();

    /// <summary>
    /// The gratuity the client chose (6.9): never below the house rate on the version, at most 50%. The house gratuity keeps its label
    /// and its settings; a version without one gains "Gratuity".
    /// </summary>
    public static string? Gratuity(CateringCharges charges, int? requestedPpm, out CateringCharges result, out bool changed)
    {
        result = charges;
        changed = false;
        var house = charges.Gratuity?.RatePpm ?? 0;
        if (requestedPpm is not int requested || requested == house) return null;
        if (requested < house) return $"The gratuity can't be below {house / 10_000m:0.##}%.";
        if (requested > MaxGratuityPpm) return "The gratuity can be at most 50%.";
        result = charges with { Gratuity = (charges.Gratuity ?? new CateringGratuity("Gratuity", 0)) with { RatePpm = requested } };
        changed = true;
        return null;
    }

    /// <summary>A change request's text, name and email, checked (6.4).</summary>
    public static string? CheckChangeRequest(string? name, string? email, string? body)
    {
        var n = (name ?? "").Trim();
        var e = (email ?? "").Trim();
        var b = (body ?? "").Trim();
        if (n.Length is 0 or > 120) return "Enter your name.";
        if (e.Length is < 3 or > 254 || !e.Contains('@') || e.Contains(' ')) return "Enter the email we can answer.";
        if (b.Length == 0) return "Tell us what you would like to change.";
        if (b.Length > 2000) return "Keep the request to 2,000 characters.";
        return null;
    }
}

/// <summary>The client's picks on one line: one entry per choice group, as the line editor sends them.</summary>
public sealed record CateringLineChoicePicks(Guid LineId, IReadOnlyList<CateringLinePick> Picks);

/// <summary>What the client chose on the page (6.2): the optional lines to add, and the package picks by line.</summary>
public sealed record CateringProposalPicks(IReadOnlyList<Guid>? OptionalLineIds = null, IReadOnlyList<CateringLineChoicePicks>? Choices = null);

/// <summary>The groups a line's item offers, for the page's "Choose 2" (6.2).</summary>
public sealed record CateringLineGroups(Guid LineId, IReadOnlyList<CateringChoiceGroup> Groups);

/// <summary>
/// Applies the client's picks to the offered lines (6.2). Ticked optional lines are added to the total; package picks are checked as a
/// guest's (every group within its bounds) and reprice the line by the options' price changes, from the price frozen on the version.
/// With choices closed, the version must be accepted as offered and every included line's groups must already be complete.
/// </summary>
public static class CateringClientPicks
{
    public static string? Apply(
        IReadOnlyList<CateringLine> offered,
        CateringProposalPicks? picks,
        IReadOnlyList<CateringLineGroups> groups,
        bool choicesOpen,
        out List<CateringLine> lines,
        out bool changed)
    {
        lines = offered.ToList();
        changed = false;
        var optional = picks?.OptionalLineIds ?? [];
        var choices = picks?.Choices ?? [];
        if (optional.Distinct().Count() != optional.Count) return "An optional item is ticked twice.";
        if (choices.Select(c => c.LineId).Distinct().Count() != choices.Count) return "A package is chosen twice.";

        foreach (var id in optional)
        {
            var index = lines.FindIndex(l => l.Id == id);
            if (index < 0 || lines[index].Status != CateringLineStatuses.Optional) return "That optional item is not on this proposal.";
            if (!choicesOpen) return Closed;
            lines[index] = lines[index] with { Status = CateringLineStatuses.Included };
            changed = true;
        }

        foreach (var entry in choices)
        {
            var index = lines.FindIndex(l => l.Id == entry.LineId);
            if (index < 0) return "That item is not on this proposal.";
            var line = lines[index];
            var itemGroups = groups.FirstOrDefault(g => g.LineId == line.Id)?.Groups ?? [];
            if (itemGroups.Count == 0) return $"{line.Name} has no choices.";
            var error = CateringChoices.Resolve(line.Name, itemGroups, entry.Picks, strict: true, out var resolved);
            if (error is not null) return error;
            var before = line.Choices ?? [];
            if (Same(before, resolved)) continue;
            if (!choicesOpen) return Closed;
            var price = line.UnitPriceCents - CateringChoices.PriceChange(before) + CateringChoices.PriceChange(resolved);
            if (price < 0) return $"{line.Name}: those choices take the price below zero.";
            lines[index] = line with { Choices = resolved, UnitPriceCents = price };
            changed = true;
        }

        foreach (var line in lines.Where(l => CateringLineStatuses.InTotal(l.Status)))
        {
            var open = (line.Choices ?? []).FirstOrDefault(c => !c.Complete);
            if (open is null) continue;
            if (!choicesOpen) return $"{line.Name} still needs its choices, and choices are closed. Ask for a change.";
            return open.Min == open.Max ? $"{line.Name}: choose {open.Min} for {open.Name}." : $"{line.Name}: choose at least {open.Min} for {open.Name}.";
        }
        return null;
    }

    private const string Closed = "Choices are closed. Ask for a change if you need something different.";

    private static bool Same(IReadOnlyList<CateringLineChoice> before, IReadOnlyList<CateringLineChoice> after)
    {
        static string Key(IReadOnlyList<CateringLineChoice> list) =>
            string.Join("|", list.OrderBy(c => c.GroupId).Select(c => $"{c.GroupId}:{string.Join(",", c.Picks.Select(p => p.Id).OrderBy(x => x))}"));
        return Key(before) == Key(after);
    }
}

/// <summary>Send (6.5, 6.6): which versions to offer (none: the draft alone), the link's last day, and the day choices close.</summary>
public sealed record CateringSendOfferCommand(IReadOnlyList<Guid>? VersionIds = null, DateOnly? ExpiresOn = null, DateOnly? ChoicesLockOn = null);

/// <summary>Accept (6.2, 6.3): the option, the typed name and the tick for its version number, the picks, a gratuity, and where it came from.</summary>
public sealed record CateringProposalAcceptCommand(
    string Token,
    uint BookingVersion,
    Guid VersionId,
    string? Name,
    bool Agreed,
    int StatedVersionNumber,
    CateringProposalPicks? Picks = null,
    int? GratuityPpm = null,
    string? IpAddress = null,
    string? UserAgent = null);

/// <summary>Ask for a change (6.4).</summary>
public sealed record CateringChangeRequestCommand(string Token, Guid? VersionId, string? Name, string? Email, string? Body);

/// <summary>A change request as staff see it.</summary>
public sealed record CateringChangeRequest(Guid Id, Guid LeadId, string Name, string Email, string Body, int VersionNumber, DateTime CreatedAt, DateTime? ResolvedAt);

/// <summary>What the page shows of the payment schedule before there is a job (6.9): the deposit due on acceptance, and the balance.</summary>
public sealed record CateringSchedulePreview(int TotalCents, int DepositCents, DateTime? BalanceDueAt, int BalanceCents, int? DepositPpm);

/// <summary>One option on a link (6.6): its label, its own state, the version, what the client may choose, the schedule, and the house gratuity.</summary>
public sealed record CateringProposalOption(
    string Label,
    string State,
    CateringPublicProposal Proposal,
    IReadOnlyList<CateringLineGroups> Groups,
    CateringSchedulePreview Schedule,
    CateringGratuity? HouseGratuity,
    bool ChosenByClient);

/// <summary>The acceptance as the page and the quote show it (6.3, 6.9).</summary>
public sealed record CateringAcceptanceView(
    string SignerName,
    DateTime AcceptedAt,
    int VersionNumber,
    Guid OfferedVersionId,
    Guid AcceptedVersionId,
    int AcceptedVersionNumber,
    bool ChosenByClient,
    string Method,
    Guid? FulfillmentId,
    int DepositCents,
    int DepositPaidCents,
    bool Confirmed,
    bool PaymentFailed,
    string? IpAddress = null,
    long BookingRowVersion = 0);

/// <summary>
/// The proposal page (Sprint 6): its state, the options, the acceptance once there is one, and the booking version the page was read at.
/// FirstView is true only on the request that recorded the link's first open (6.1). Preview pages (6.7) are never recorded.
/// </summary>
public sealed record CateringProposalPageView(
    string State,
    Guid? LinkId,
    Guid LeadId,
    uint BookingVersion,
    DateTime? ExpiresAt,
    DateTime? ChoicesLockAt,
    IReadOnlyList<CateringProposalOption> Options,
    CateringAcceptanceView? Acceptance,
    string? ClientName = null,
    bool FirstView = false,
    bool Preview = false,
    /// <summary>The location's IANA zone, for the page's dates and times.</summary>
    string? TimeZone = null,
    /// <summary>The client's email, to prefill Ask for a change (6.4).</summary>
    string? ClientEmail = null);

/// <summary>The total as the client picks (6.2): the same rules Accept applies, for the option and picks named.</summary>
public sealed record CateringProposalPriceCommand(string Token, Guid VersionId, CateringProposalPicks? Picks, int? GratuityPpm);

/// <summary>The money and schedule for those picks, or the sentence that says what is still to choose.</summary>
public sealed record CateringProposalPrice(CateringProposalMoney Money, CateringSchedulePreview Schedule, string? Problem);

/// <summary>An accepted proposal: the record, the unconfirmed job it made, and the quote.</summary>
public sealed record CateringProposalAccepted(CateringAcceptanceView Acceptance, CateringJob Job, Guid LeadId, string? ClientName);

public sealed record CateringProposalAcceptWrite(CateringProposalAccepted? Accepted, CateringProposalPageView? Current, string? Error, string? ErrorCode)
{
    public bool IsSuccess => Accepted is not null && ErrorCode is null;

    public static CateringProposalAcceptWrite Ok(CateringProposalAccepted accepted) => new(accepted, null, null, null);

    public static CateringProposalAcceptWrite Fail(string error, string errorCode) => new(null, null, error, errorCode);

    public static CateringProposalAcceptWrite Stale(CateringProposalPageView current) =>
        new(null, current, "This proposal changed while you were reading it.", CateringFailureCodes.Conflict);
}

/// <summary>A proposal's deposit was paid (6.9): the booking is confirmed when it was waiting on it.</summary>
public sealed record CateringProposalSettled(CateringJob Job, Guid LeadId, bool Confirmed, string? ClientName);

/// <summary>The quote's Versions tab (6.6): each version with its status, when it was sent, whose it is, and its total.</summary>
public sealed record CateringQuoteVersion(Guid Id, int Number, string Status, DateTime CreatedAt, DateTime? SentAt, bool ChosenByClient, int? TotalCents,
    /// <summary>Sprint 7.4: the first time a link offering this version was opened, whether the client accepted it, and what changed from the version before.</summary>
    DateTime? ViewedAt = null,
    bool Accepted = false,
    IReadOnlyList<string>? Changes = null);

/// <summary>One line of the quote's Activity: sent, emailed, viewed, change requested, accepted, deposit paid.</summary>
public sealed record CateringQuoteActivity(string Kind, DateTime At, string Text);

/// <summary>The newest link, as the quote shows it (6.1, 6.5, 6.10).</summary>
public sealed record CateringQuoteLinkInfo(
    Guid LinkId,
    IReadOnlyList<int> VersionNumbers,
    string State,
    DateTime CreatedAt,
    DateTime? ExpiresAt,
    DateTime? ViewedAt,
    string? EmailedTo,
    DateTime? EmailedAt);

/// <summary>Everything the proposal page adds to the quote screen.</summary>
public sealed record CateringQuoteProposalFacts(
    IReadOnlyList<CateringQuoteVersion> Versions,
    CateringQuoteLinkInfo? Link,
    IReadOnlyList<CateringQuoteActivity> Activity,
    IReadOnlyList<CateringChangeRequest> OpenChanges,
    CateringAcceptanceView? Acceptance,
    DateTime? ChoicesLockAt);
