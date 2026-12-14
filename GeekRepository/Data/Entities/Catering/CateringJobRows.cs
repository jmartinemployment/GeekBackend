using GeekRepository.Infrastructure.Catering;

namespace GeekRepository.Data.Entities.Catering;

public sealed class CateringAccountRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string Name { get; set; } = "";
    public string? BillingEmail { get; set; }
    public string? Terms { get; set; }
    public int? CreditLimitCents { get; set; }
    public bool TaxExempt { get; set; }
    public string? TaxCertificate { get; set; }
    public DateOnly? TaxCertificateExpiresOn { get; set; }
    public string? AccountGoCustomerId { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>An AccountGo record sent for one job revision (0120_geek_catering_account_go_links.sql).</summary>
public sealed class CateringAccountGoDocumentRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid FulfillmentId { get; set; }
    public int Revision { get; set; }
    public string Kind { get; set; } = "";
    public string AccountGoId { get; set; } = "";
    public string? AccountGoNumber { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringContactRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringAccountContactRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid AccountId { get; set; }
    public Guid ContactId { get; set; }
}

public sealed class CateringPaymentRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public Guid? FulfillmentId { get; set; }
    public int AmountCents { get; set; }
    public string Purpose { get; set; } = "";
    public DateTime? VoidedAt { get; set; }
    public string? VoidReason { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>The payment's receipt in Geek-Accounting, credited to the customer's advances (0165, P2.4).</summary>
    public string? AccountGoReceiptId { get; set; }
    /// <summary>How much of that receipt is not applied to an invoice yet.</summary>
    public int? AccountGoUnappliedCents { get; set; }
    /// <summary>Track P3.5: the payment's id in Geek-POS, the method ("Visa •••• 4242"), and what was refunded since (P3.6).</summary>
    public Guid? PosPaymentId { get; set; }
    public string? MethodSummary { get; set; }
    public int RefundedCents { get; set; }
}

public sealed class CateringDocumentRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid? FulfillmentId { get; set; }
    public Guid? ProposalVersionId { get; set; }
    public int Revision { get; set; }
    public string Kind { get; set; } = "";
    public byte[] Pdf { get; set; } = [];
    public DateTime? VoidedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringProposalLinkRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid ProposalVersionId { get; set; }
    public byte[] TokenHash { get; set; } = [];
    public DateTime? RevokedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>Sprint 6 (0188): the offer this link carries, its last moment, its first open, and where it was emailed.</summary>
    public Guid? OfferId { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? FirstViewedAt { get; set; }
    public string? EmailedTo { get; set; }
    public DateTime? EmailedAt { get; set; }
}

public sealed class CateringBookingRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    /// <summary>Earlier data only (0164): catering's own account, until its business connects Geek-Accounting.</summary>
    public Guid? AccountId { get; set; }
    /// <summary>Earlier data only (0164): catering's own contact, until its business connects Geek-Accounting.</summary>
    public Guid? ContactId { get; set; }
    /// <summary>The Geek-Accounting customer (cus_...). Null on a quote that is still a lead.</summary>
    public string? AccountGoCustomerId { get; set; }
    /// <summary>The Geek-Accounting contact (cont_...) for this booking.</summary>
    public string? AccountGoContactId { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>Sprint 5.6 (0185): what the guest gave at checkout.</summary>
    public string? PoNumber { get; set; }
    public string? CostCenter { get; set; }
    public bool TaxExemptRequested { get; set; }
    /// <summary>Whether the client sees a subtotal per part (0173, Sprint 3.5). The booking total always shows.</summary>
    public bool ShowPartSubtotals { get; set; } = true;

    /// <summary>Postgres xmin. Not a column in 0104.</summary>
    public uint Version { get; set; }
}

public sealed class CateringLeadRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public Guid LocationId { get; set; }
    public string? Source { get; set; }
    public string? Notes { get; set; }

    /// <summary>The guest's own answers on a short quote request (0158), kept exactly as given.</summary>
    public DateOnly? EventDate { get; set; }
    public int? ApproximateGuests { get; set; }
    public string? ServiceStyle { get; set; }
    public string? Budget { get; set; }
    public string? Message { get; set; }
    /// <summary>What the person asking gave (0164), kept until the customer is created in Geek-Accounting, then cleared.</summary>
    public string? RequesterName { get; set; }
    public string? RequesterEmail { get; set; }
    public string? RequesterPhone { get; set; }
    public string? RequesterCompany { get; set; }

    // Sprint 7 (0189): staff's stage facts, and the day a follow-up is due.
    public DateTime? ContactedAt { get; set; }
    public DateTime? LostAt { get; set; }
    public string? LostReason { get; set; }
    public DateOnly? FollowUpOn { get; set; }

    public DateTime CreatedAt { get; set; }
}

public sealed class CateringProposalVersionRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public int VersionNumber { get; set; }

    // Null until known (0158): a short quote request's draft leaves what the guest did not say empty.
    public int? GuestCount { get; set; }
    public string? ServiceStyle { get; set; }
    public DateTime? KitchenReadyAt { get; set; }
    public DateTime? DriverPickupAt { get; set; }
    public DateTime? DeliverByAt { get; set; }
    public DateTime? ServeEndAt { get; set; }
    public string? Venue { get; set; }
    public string? DietaryNotes { get; set; }
    /// <summary>Notes by destination (0170, Sprint 2.5). DietaryNotes is the kitchen note.</summary>
    public string? ClientNote { get; set; }
    public string? DriverNote { get; set; }
    public string? InternalNote { get; set; }
    /// <summary>jsonb list of {guests, need, allergen}.</summary>
    public string DietaryNeeds { get; set; } = "[]";
    /// <summary>jsonb CateringCharges (0174, Sprint 4.1).</summary>
    public string Charges { get; set; } = "{}";
    /// <summary>jsonb CateringChargeTaxes (0175, Sprint 4.2): the taxes the charges were saved with.</summary>
    public string ChargeTaxes { get; set; } = "{}";

    /// <summary>The delivery zone the version quotes (0159). A pickup has none.</summary>
    public Guid? DeliveryZoneId { get; set; }

    // Frozen the first time the version is sent (0159): what the client sees and accepts. Null until then.
    public int? DeliveryFeeCents { get; set; }
    public int? TaxRatePpm { get; set; }
    public string? Terms { get; set; }
    public DateTime? SentAt { get; set; }

    /// <summary>Sprint 6.2 (0188): written from the client's picks, derived from the version offered; choices close at ChoicesLockAt.</summary>
    public bool ChosenByClient { get; set; }
    public Guid? DerivedFromVersionId { get; set; }
    public DateTime? ChoicesLockAt { get; set; }

    public string Status { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public uint Version { get; set; }
}

public sealed class CateringProposalLineRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid ProposalVersionId { get; set; }
    public Guid CateringItemId { get; set; }
    public string Name { get; set; } = "";
    public string PricingMode { get; set; } = "";
    public int? Servings { get; set; }
    public int Quantity { get; set; }
    public int UnitPriceCents { get; set; }
    public int SortOrder { get; set; }
    /// <summary>Sprint 2.4 (0169): see <see cref="GeekApplication.Models.Catering.CateringLine"/>.</summary>
    public bool FollowsGuests { get; set; }
    public string Status { get; set; } = "included";
    public string? Section { get; set; }
    public string? ClientNote { get; set; }
    public string? KitchenNote { get; set; }
    /// <summary>The Geek-Accounting tax and rate the line was saved with (0175, Sprint 4.2); null and 0 when untaxed.</summary>
    public string? AccountGoTaxId { get; set; }
    public decimal TaxRate { get; set; }
    /// <summary>The item's unit cost when the line was saved (0177, Sprint 4.5).</summary>
    public int? UnitCostCents { get; set; }
    /// <summary>jsonb list of CateringLineChoice (0184, Sprint 5.3): the picks as the line saved them.</summary>
    public string Choices { get; set; } = "[]";
}

public sealed class CateringFulfillmentRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public Guid? BookingId { get; set; }
    /// <summary>The part's name on a booking with several parts (0173, Sprint 3.5): "Breakfast", "Lunch".</summary>
    public string? PartName { get; set; }
    /// <summary>Earlier data only (0164).</summary>
    public Guid? AccountId { get; set; }
    /// <summary>Earlier data only (0164).</summary>
    public Guid? ContactId { get; set; }
    public string? AccountGoCustomerId { get; set; }
    public string? AccountGoContactId { get; set; }
    public Guid? SourceProposalVersionId { get; set; }
    public string Channel { get; set; } = "";
    public string ServiceStyle { get; set; } = "";
    public int GuestCount { get; set; }
    public string Venue { get; set; } = "";
    public string? DietaryNotes { get; set; }
    /// <summary>Notes by destination (0170, Sprint 2.5). DietaryNotes is the kitchen note.</summary>
    public string? ClientNote { get; set; }
    public string? DriverNote { get; set; }
    public string? InternalNote { get; set; }
    /// <summary>jsonb list of {guests, need, allergen}.</summary>
    public string DietaryNeeds { get; set; } = "[]";
    /// <summary>jsonb CateringCharges (0174, Sprint 4.1).</summary>
    public string Charges { get; set; } = "{}";
    /// <summary>jsonb CateringChargeTaxes (0175, Sprint 4.2): the taxes the charges were saved with.</summary>
    public string ChargeTaxes { get; set; } = "{}";
    public DateTime KitchenReadyAt { get; set; }
    public DateTime DriverPickupAt { get; set; }
    public DateTime DeliverByAt { get; set; }
    public DateTime ServeEndAt { get; set; }
    public string Status { get; set; } = "";
    public int Revision { get; set; }
    public Guid? DeliveryZoneId { get; set; }
    public int DeliveryFeeCents { get; set; }
    /// <summary>Sprint 5.6 (0185): a storefront order held for payment until this moment; null once paid, or for any other job.</summary>
    public DateTime? HoldExpiresAt { get; set; }
    /// <summary>Sprint 5.7 (0185): a storefront order over the auto-accept limit, waiting for staff to accept or decline it.</summary>
    public bool AwaitingAcceptance { get; set; }
    /// <summary>Sprint 5.6 (0185): the guest's link to the order (confirmation page, email, Order again).</summary>
    public string? GuestToken { get; set; }
    /// <summary>Sprint 8.4 (0190): the party room a party-room job holds.</summary>
    public Guid? RoomId { get; set; }
    /// <summary>Sprint 9.5 and 9.6 (0191): the driver (a person of the business), vehicle, stop order, and the stop's times.</summary>
    public string? DriverId { get; set; }
    public string? DriverName { get; set; }
    public string? Vehicle { get; set; }
    public int? StopOrder { get; set; }
    public DateTime? OnMyWayAt { get; set; }
    public DateTime? ArrivedAt { get; set; }
    /// <summary>Sprint 10.3 (0192): the standing order and local day this job was generated for.</summary>
    public Guid? StandingOrderId { get; set; }
    public DateOnly? StandingOccurrence { get; set; }
    public DateTime CreatedAt { get; set; }
    public uint Version { get; set; }
}

public sealed class CateringFulfillmentLineRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid FulfillmentId { get; set; }
    public Guid CateringItemId { get; set; }
    public string Name { get; set; } = "";
    public string PricingMode { get; set; } = "";
    public int? Servings { get; set; }
    public int Quantity { get; set; }
    public int UnitPriceCents { get; set; }
    public int SortOrder { get; set; }
    /// <summary>Sprint 2.4 (0169): see <see cref="GeekApplication.Models.Catering.CateringLine"/>.</summary>
    public bool FollowsGuests { get; set; }
    public string Status { get; set; } = "included";
    public string? Section { get; set; }
    public string? ClientNote { get; set; }
    public string? KitchenNote { get; set; }
    /// <summary>The Geek-Accounting tax and rate the line was saved with (0175, Sprint 4.2); null and 0 when untaxed.</summary>
    public string? AccountGoTaxId { get; set; }
    public decimal TaxRate { get; set; }
    /// <summary>The item's unit cost when the line was saved (0177, Sprint 4.5).</summary>
    public int? UnitCostCents { get; set; }
    /// <summary>jsonb list of CateringLineChoice (0184, Sprint 5.3): the picks as the line saved them.</summary>
    public string Choices { get; set; } = "[]";
}

public sealed class CateringFulfillmentRevisionRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid FulfillmentId { get; set; }
    public int Revision { get; set; }
    public string Summary { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    /// <summary>Who saved the revision (0172, Sprint 3.1); stamped from the request by CateringDbContext. Null for a guest or the system.</summary>
    public string? AuthorId { get; set; }
    public string? AuthorName { get; set; }
    /// <summary>jsonb list of CateringFieldChange: each field changed, old and new (0172).</summary>
    public string Changes { get; set; } = "[]";
}

/// <summary>What catering alone keeps about a Geek-Accounting customer (0164). Name, terms and contacts are Geek-Accounting's.</summary>
public sealed class CateringCustomerSettingsRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public string AccountGoCustomerId { get; set; } = "";
    public bool TaxExempt { get; set; }
    public string? TaxCertificate { get; set; }
    public DateOnly? TaxCertificateExpiresOn { get; set; }
    public bool PoRequired { get; set; }
    public bool CostCenterRequired { get; set; }
    public bool PayLater { get; set; }
    public string? DefaultDeliveryNotes { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>The event-fed copy of a Geek-Accounting customer (0163). Written by the event receiver; read here.</summary>
public sealed class CateringBooksCustomerRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public string CustomerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Terms { get; set; }
    public long? CreditLimitCents { get; set; }
    public bool Archived { get; set; }
    public long Sequence { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>The event-fed copy of a Geek-Accounting contact (0163).</summary>
public sealed class CateringBooksContactRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public string ContactId { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public bool IsPrimary { get; set; }
    public bool IsBillTo { get; set; }
    /// <summary>What the person does for this customer (0167); the same person can hold another role at another customer.</summary>
    public string? Role { get; set; }
    public bool Deleted { get; set; }
    public long Sequence { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A row in the business's notification feed (0166, Sprint 2.1).</summary>
public sealed class CateringNotificationRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Detail { get; set; }
    public Guid? JobId { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>Sprint 6 (0188): the quote a proposal notification is about.</summary>
    public Guid? QuoteId { get; set; }
}

/// <summary>One person's read mark on one notification (0166).</summary>
public sealed class CateringNotificationReadRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid NotificationId { get; set; }
    public string Person { get; set; } = "";
    public DateTime ReadAt { get; set; }
}

/// <summary>The event-fed copy of a Geek-Accounting tax (0175, Sprint 4.2). Written by tax.changed and the seed; read for resolving.</summary>
public sealed class CateringBooksTaxRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public string TaxId { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Rate { get; set; }
    public bool IsActive { get; set; } = true;
    public DateOnly? EffectiveFrom { get; set; }
    public DateOnly? RetiredFrom { get; set; }
    public string? ReplacedByTaxId { get; set; }
    public long Sequence { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A catering tax category mapped to a Geek-Accounting tax (0175); a null tax is "no tax".</summary>
public sealed class CateringTaxCategoryRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public string Category { get; set; } = "";
    public string? AccountGoTaxId { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>One installment of a booking's payment schedule (0176, Sprint 4.3).</summary>
public sealed class CateringInstallmentRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public int Number { get; set; }
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
    public int AmountCents { get; set; }
    public DateTime DueAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A Geek-Accounting document of a booking (0179, Sprint 4.7): invoice, delta invoice or credit note.</summary>
public sealed class CateringBookingInvoiceRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public string AccountGoId { get; set; } = "";
    public string? Number { get; set; }
    public string Kind { get; set; } = "";
    public int CoveredCents { get; set; }
    /// <summary>jsonb list of CateringInvoiceGroup.</summary>
    public string Groups { get; set; } = "[]";
    public string Revisions { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? VoidedAt { get; set; }
}

/// <summary>A Geek-POS event already applied (0180, Track P3): a repeat of the same id changes nothing.</summary>
public sealed class CateringPosEventReceiptRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public string EventId { get; set; } = "";
    public string Type { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
}

/// <summary>A buyer's dispute of a payment (0180, Track P3.4): open ones are rows on Today.</summary>
public sealed class CateringPosDisputeRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public Guid PosDisputeId { get; set; }
    public Guid? FulfillmentId { get; set; }
    public string? Reference { get; set; }
    public string? Reason { get; set; }
    public int AmountCents { get; set; }
    public string Currency { get; set; } = "USD";
    public string Status { get; set; } = "open";
    public string? Outcome { get; set; }
    public DateTime? RespondBy { get; set; }
    public DateTime OpenedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
}

/// <summary>A message a business sent (0182, Track P4).</summary>
public sealed class CateringEmailMessageRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public string? ProviderId { get; set; }
    public string Recipient { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string Subject { get; set; } = "";
    public Guid? FulfillmentId { get; set; }
    public string Status { get; set; } = "sent";
    public string? Detail { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A sign-in code for a house account (0185, Sprint 5.6): its hash, its email, how many tries, and when it was used.</summary>
public sealed class CateringHouseCodeRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public string Email { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public string? ContactId { get; set; }
    public string CodeHash { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? UsedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>An offer (0188, Sprint 6.6): one to three versions of a booking on one link. Accepting one closes it.</summary>
public sealed class CateringProposalOfferRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    /// <summary>jsonb list of proposal version ids, in option order (A, B, C).</summary>
    public string VersionIds { get; set; } = "[]";
    public Guid? AcceptedVersionId { get; set; }
    public DateTime? ClosedAt { get; set; }
    public DateTime? SupersededAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>A client's acceptance (0188, Sprint 6.3): typed name, time, IP address, versions, and the booking row version they saw.</summary>
public sealed class CateringProposalAcceptanceRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public Guid LinkId { get; set; }
    public Guid? OfferId { get; set; }
    public Guid OfferedVersionId { get; set; }
    public Guid AcceptedVersionId { get; set; }
    public int VersionNumber { get; set; }
    public string Method { get; set; } = "typed_name";
    public string SignerName { get; set; } = "";
    /// <summary>jsonb, reserved for a drawn signature; null for a typed name.</summary>
    public string? Signature { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public long BookingRowVersion { get; set; }
    public Guid? FulfillmentId { get; set; }
    public int DepositCents { get; set; }
    public DateTime? PaymentFailedAt { get; set; }
    public DateTime AcceptedAt { get; set; }
}

/// <summary>A client's request for a change (0188, Sprint 6.4), open until a new version or a new Send answers it.</summary>
public sealed class CateringProposalChangeRequestRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public Guid LeadId { get; set; }
    public Guid LinkId { get; set; }
    public Guid ProposalVersionId { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
}

/// <summary>A follow-up, call or note on a quote, or a stage staff set (0189, Sprint 7.4).</summary>
public sealed class CateringLeadActivityRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public Guid LeadId { get; set; }
    public string Kind { get; set; } = "";
    public string? Body { get; set; }
    public string CreatedBy { get; set; } = "";
    public string? CreatedByName { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>A staff member who signed in to the business (0189, Sprint 7.5), so tasks can be given to them by name.</summary>
public sealed class CateringPersonRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Email { get; set; }
    public DateTime LastSeenAt { get; set; }
}

/// <summary>A task on a quote, a job or an account (0189, Sprint 7.5).</summary>
public sealed class CateringTaskRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public string SubjectKind { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string Title { get; set; } = "";
    public DateOnly DueOn { get; set; }
    public string OwnerId { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? DoneAt { get; set; }
    public string? DoneBy { get; set; }
}

/// <summary>A party room at a location and how many guests it seats (0190, Sprint 8.4).</summary>
public sealed class CateringRoomRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string Name { get; set; } = "";
    public int Capacity { get; set; }
    public bool Active { get; set; } = true;
    public DateTime CreatedAt { get; set; }
}

/// <summary>The revision a job's paper was last printed at (0191, Sprint 9.1).</summary>
public sealed class CateringPaperPrintRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid FulfillmentId { get; set; }
    public string Kind { get; set; } = "";
    public int Revision { get; set; }
    public DateTime PrintedAt { get; set; }
    public string? PrintedBy { get; set; }
}

/// <summary>One prep task checked off on a job, at the quantity it had then (0191, Sprint 9.2).</summary>
public sealed class CateringPrepCheckRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid FulfillmentId { get; set; }
    public string TaskKey { get; set; } = "";
    public decimal Quantity { get; set; }
    public int Revision { get; set; }
    public DateTime CheckedAt { get; set; }
    public string? CheckedBy { get; set; }
}

/// <summary>A standing order (0192, Sprint 10.3): weekdays, a local time, a template, and the next occurrence to generate.</summary>
public sealed class CateringStandingOrderRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string CustomerId { get; set; } = "";
    public string? ContactId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>jsonb list of weekday names.</summary>
    public string Weekdays { get; set; } = "[]";
    public TimeOnly LocalTime { get; set; }
    public int GenerateDaysAhead { get; set; } = 7;
    public DateOnly StartsOn { get; set; }
    public DateOnly? EndsOn { get; set; }
    public bool Active { get; set; } = true;
    /// <summary>jsonb CateringStandingTemplate.</summary>
    public string Template { get; set; } = "{}";
    public DateOnly? NextOn { get; set; }
    public DateOnly? LastGeneratedOn { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
}

/// <summary>A person's sign-in as a client of the business (0193): their request, then the account staff linked them to.</summary>
public sealed class CateringClientLoginRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public string UserId { get; set; } = "";
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Company { get; set; }
    public string? Phone { get; set; }
    public string Status { get; set; } = "pending";
    public string? CustomerId { get; set; }
    public string? ContactId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
}

/// <summary>An invitation to sign in as a client of an account (0193). Only the token's SHA-256 is kept.</summary>
public sealed class CateringClientInviteRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public string TokenHash { get; set; } = "";
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public string? ContactId { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? AcceptedAt { get; set; }
    public string? AcceptedBy { get; set; }
    public DateTime? RevokedAt { get; set; }
}
