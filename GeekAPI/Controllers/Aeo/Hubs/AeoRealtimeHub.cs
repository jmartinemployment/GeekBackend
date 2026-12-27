using GeekAPI.Auth;
using GeekApplication.Interfaces.Aeo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Controllers.Aeo.Hubs;

/// <summary>
/// Realtime SignalR hub for AEO sweep progress events at <c>/hubs/aeo-realtime</c>.
/// Restricted to authenticated operator/admin users and scoped by site ownership.
/// </summary>
[Authorize(Policy = AeoAuthConstants.OperatorPolicy)]
public sealed class AeoRealtimeHub(
    IAeoRepository repo,
    ILogger<AeoRealtimeHub> logger) : Hub
{
    public const string Path = "/hubs/aeo-realtime";

    public static string SiteSweepGroup(Guid siteId) => $"aeo:site:{siteId:D}";

    public async Task JoinSiteSweep(Guid siteId)
    {
        var ownerUserId = AeoAuthConstants.GetOwnerUserId(Context.User);
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new HubException("Unauthorized");

        var site = await repo.GetSiteAsync(siteId, ownerUserId, Context.ConnectionAborted);
        if (site is null)
        {
            logger.LogWarning("User {UserId} denied JoinSiteSweep for site {SiteId}.", ownerUserId, siteId);
            throw new HubException("Forbidden");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, SiteSweepGroup(siteId), Context.ConnectionAborted);
    }

    public Task LeaveSiteSweep(Guid siteId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, SiteSweepGroup(siteId), Context.ConnectionAborted);
}
