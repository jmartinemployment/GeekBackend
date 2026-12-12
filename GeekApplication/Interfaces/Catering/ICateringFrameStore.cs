using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>The staff frame (Sprint 2.1): search across the active business, and its notifications with a read mark per person.</summary>
public interface ICateringFrameStore
{
    /// <summary>Matches from two characters: name, email, phone (by its digits) or the start of a job number. Five of each kind.</summary>
    Task<Result<CateringSearchResults>> SearchAsync(string query, CancellationToken ct = default);

    Task<Result<CateringNotification>> AddNotificationAsync(AddCateringNotificationCommand command, CancellationToken ct = default);

    /// <summary>Newest first, as <paramref name="person"/> sees them, with their unread count.</summary>
    Task<Result<CateringNotificationFeed>> NotificationsAsync(string person, int limit, CancellationToken ct = default);

    /// <summary>Marks one notification read for the person, or all of them when NotificationId is null.</summary>
    Task<Result<CateringNotificationFeed>> MarkReadAsync(MarkCateringNotificationsReadCommand command, CancellationToken ct = default);
}
