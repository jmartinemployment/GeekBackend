namespace GeekApplication.Models.Catering;

/// <summary>
/// The staff frame's search (Sprint 2.1): customers, contacts, jobs and quotes whose name, phone, email or job number match, up to five
/// of each. Id is what the screen opens: a Geek-Accounting customer id (cus_...), a contact's customer id, a job id or a quote (lead) id.
/// </summary>
public sealed record CateringSearchResults(
    IReadOnlyList<CateringSearchHit> Accounts,
    IReadOnlyList<CateringSearchHit> Contacts,
    IReadOnlyList<CateringSearchHit> Jobs,
    IReadOnlyList<CateringSearchHit> Quotes)
{
    public static readonly CateringSearchResults Empty = new([], [], [], []);
}

/// <summary>One result: its title and the second line the frame shows under it.</summary>
public sealed record CateringSearchHit(string Id, string Title, string? Detail, DateTime? When = null);

public static class CateringNotificationTypes
{
    public const string PaymentRecorded = "payment_recorded";
    public const string StorefrontOrder = "storefront_order";
    /// <summary>Sprint 5.7: a storefront order over the auto-accept limit waits for Accept or Decline.</summary>
    public const string StorefrontWaiting = "storefront_waiting";
}

/// <summary>A notification as one person sees it: Read is their own mark.</summary>
public sealed record CateringNotification(Guid Id, string Type, string Title, string? Detail, Guid? JobId, DateTime CreatedAt, bool Read);

public sealed record CateringNotificationFeed(int Unread, IReadOnlyList<CateringNotification> Items);

/// <summary>CreatedBy is the GeekOAuth subject who caused it, if a person did; the row is read for them already.</summary>
public sealed record AddCateringNotificationCommand(string Type, string Title, string? Detail, Guid? JobId, string? CreatedBy);

public sealed record MarkCateringNotificationsReadCommand(string Person, Guid? NotificationId);
