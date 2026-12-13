using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;

namespace GeekAPI.Services.Catering;

/// <summary>
/// The staff frame's notifications (Sprint 2.1): one row in the business's feed, read already for the person who caused it, and pushed
/// to every open staff screen so the bell's count rises without a reload. A notification that cannot be written never fails the action
/// that caused it.
/// </summary>
public sealed class CateringNotifications(ICateringFrameStore store, CateringLiveEvents live, ILogger<CateringNotifications> logger)
{
    public async Task AddAsync(Guid businessId, string type, string title, string? detail, Guid? jobId, string? createdBy, CancellationToken ct = default,
        Guid? quoteId = null)
    {
        var added = await store.AddNotificationAsync(new AddCateringNotificationCommand(type, title, detail, jobId, createdBy, quoteId), ct);
        if (!added.IsSuccess)
        {
            logger.LogWarning("Notification {Type} for business {BusinessId} was not recorded: {Error}", type, businessId, added.Error);
            return;
        }
        await live.PublishAsync(businessId, "NotificationAdded", jobId, CateringLiveEvents.Today, CateringLiveEvents.Kitchen, CateringLiveEvents.Drive);
    }
}
