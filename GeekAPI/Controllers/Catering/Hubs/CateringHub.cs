using GeekAPI.Services.Catering;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Controllers.Catering.Hubs;

/// <summary>
/// Geek-Cater's live screens at <c>/hubs/catering</c> (P1.4), on GeekAPI's SignalR, mapped with WebSockets and Server-Sent Events
/// only; long polling is off, so nothing polls. The browser connects directly with a single-use ticket from
/// <c>POST api/catering/live/ticket</c> (query <c>ticket</c>), and joins only its business's groups for the scopes the ticket holds.
/// There is no join method a client can call. The server only sends CateringEvent (ids, never content); a screen reads what changed
/// through GeekAPI's routes. A reconnect passes <c>lastSeq</c> and receives what it missed, or Resync when that is no longer kept.
/// </summary>
[AllowAnonymous]
public sealed class CateringHub(CateringLiveTickets tickets, CateringLiveEvents events) : Hub
{
    public const string Path = "/hubs/catering";

    public override async Task OnConnectedAsync()
    {
        var query = Context.GetHttpContext()?.Request.Query;
        var ticket = tickets.Redeem(query?["ticket"].ToString());
        if (ticket is null) throw new HubException("The live ticket is missing, expired, or already used.");

        var channels = CateringLiveEvents.ChannelsFor(ticket.Scopes);
        if (channels.Count == 0) throw new HubException("These scopes open no live screen.");
        foreach (var channel in channels)
            await Groups.AddToGroupAsync(Context.ConnectionId, CateringLiveEvents.Group(ticket.BusinessId, channel)).ConfigureAwait(false);

        _ = long.TryParse(query?["lastSeq"].ToString(), out var lastSeq);
        var missed = events.Since(ticket.BusinessId, channels, lastSeq);
        if (missed is null) await Clients.Caller.SendAsync("Resync").ConfigureAwait(false);
        else foreach (var e in missed) await Clients.Caller.SendAsync("CateringEvent", e).ConfigureAwait(false);

        await base.OnConnectedAsync().ConfigureAwait(false);
    }
}
