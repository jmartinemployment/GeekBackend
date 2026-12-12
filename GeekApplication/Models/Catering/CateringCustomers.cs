namespace GeekApplication.Models.Catering;

/// <summary>
/// A Geek-Accounting customer as catering sees it (P2.3): name, email, phone, terms and contacts from the event-fed copy,
/// plus what catering alone keeps about it. Ids are Geek-Accounting public ids (cus_..., cont_...).
/// </summary>
public sealed record CateringCustomer(
    string Id,
    string Name,
    string? Email,
    string? Phone,
    string? Terms,
    long? CreditLimitCents,
    bool Archived,
    CateringCustomerSettings Settings,
    IReadOnlyList<CateringCustomerContact> Contacts);

/// <summary>What catering alone keeps about a customer. Everything else is Geek-Accounting's.</summary>
public sealed record CateringCustomerSettings(
    bool TaxExempt,
    string? TaxCertificate,
    DateOnly? TaxCertificateExpiresOn,
    bool PoRequired,
    bool CostCenterRequired,
    bool PayLater,
    string? DefaultDeliveryNotes)
{
    public static readonly CateringCustomerSettings None = new(false, null, null, false, false, false, null);
}

/// <summary>Role is what the person does for this customer; one person can belong to several customers (Sprint 2.2).</summary>
public sealed record CateringCustomerContact(string Id, string Name, string? Email, string? Phone, bool IsPrimary, bool IsBillTo, string? Role = null);

/// <summary>A new or changed customer, sent to Geek-Accounting through SaveClient. Id is null for a new one.</summary>
public sealed record SaveCateringCustomerCommand(string? Id, string? Name, string? Email, string? Phone);

/// <summary>A new or changed contact, sent to Geek-Accounting through ClientContact. Id is null for a new one.</summary>
public sealed record SaveCateringContactCommand(string? Id, string? Name, string? Email, string? Phone, bool IsPrimary, bool IsBillTo, string? Role = null);

/// <summary>Adds a contact another customer already has to this customer, with its role here (Sprint 2.2).</summary>
public sealed record LinkCateringContactCommand(string ContactId, string? Role);

/// <summary>
/// The customer and contact a job or quote is for. Either the Geek-Accounting ids of ones that exist, or the words for new ones:
/// CustomerName (a company, or the person's own name) and the contact's name, email and phone.
/// </summary>
public sealed record CateringCustomerChoice(
    string? CustomerId,
    string? ContactId,
    string? CustomerName,
    string? ContactName,
    string? ContactEmail,
    string? ContactPhone);

/// <summary>The Geek-Accounting ids a quote takes once its customer exists. The lead's own copy of the guest's details is cleared.</summary>
public sealed record AttachCateringCustomerCommand(string CustomerId, string? ContactId);

/// <summary>
/// Written to the event-fed copy the moment GeekAPI creates or changes a customer, so screens show it at once. Rows the copy
/// already has are left alone; Geek-Accounting's event follows and brings everything up to date.
/// </summary>
public sealed record SeedBooksCustomerCommand(
    string CustomerId,
    string Name,
    string? Email,
    string? Phone,
    IReadOnlyList<CateringCustomerContact> Contacts,
    bool ContactsComplete = false);

/// <summary>An account and its contacts from before P2.3, waiting to be created in the business's Geek-Accounting workspace.</summary>
public sealed record CateringLegacyAccount(
    Guid Id,
    string Name,
    string? BillingEmail,
    bool TaxExempt,
    string? TaxCertificate,
    DateOnly? TaxCertificateExpiresOn,
    IReadOnlyList<CateringLegacyContact> Contacts);

public sealed record CateringLegacyContact(Guid Id, string Name, string? Email, string? Phone);

/// <summary>Earlier accounts, and contacts on jobs that had no account. Empty once the business is imported.</summary>
public sealed record CateringLegacyPeople(IReadOnlyList<CateringLegacyAccount> Accounts, IReadOnlyList<CateringLegacyContact> LooseContacts);

/// <summary>
/// Where one earlier account (or one loose contact) now lives in Geek-Accounting. Its jobs take the new ids, its tax-exempt
/// certificate moves to the customer's settings, and the old rows are deleted.
/// </summary>
public sealed record LinkCateringLegacyCommand(
    Guid? AccountId,
    Guid? LooseContactId,
    string CustomerId,
    IReadOnlyList<CateringLegacyContactLink> Contacts);

public sealed record CateringLegacyContactLink(Guid ContactId, string AccountGoContactId);
