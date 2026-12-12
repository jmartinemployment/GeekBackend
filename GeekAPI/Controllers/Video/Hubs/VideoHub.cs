using GeekAPI.Auth;
using GeekAPI.Services.Video;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Controllers.Video.Hubs;

/// <summary>
/// Realtime hub for Geek-Video at <c>/hubs/video-realtime</c> (WebSockets + SSE only; Long Polling disabled).
/// Because <c>ApiKeyMiddleware</c> skips <c>/hubs/*</c>, <see cref="OnConnectedAsync"/> explicitly authenticates:
/// 1. Browser clients via a single-use ticket minted by <c>POST /api/geek-video/live/ticket</c> -> joins <c>workspace:{id}</c>.
/// 2. Render workers via <c>X-API-Key</c> validated by <see cref="ApiCallerKeys.Authenticate"/> == <c>geek-video-worker</c> -> joins <c>workers:video</c>.
/// Exposes zero client-callable hub methods.
/// </summary>
[AllowAnonymous]
public sealed class VideoHub(VideoLiveTickets tickets, VideoLiveEvents events) : Hub
{
    public const string Path = "/hubs/video-realtime";
    public const string WorkerCallerName = "geek-video-worker";

    public static string WorkspaceGroup(Guid workspaceId) => VideoLiveEvents.WorkspaceGroup(workspaceId);

    public override async Task OnConnectedAsync()
    {
        var http = Context.GetHttpContext();
        if (http is null)
        {
            Context.Abort();
            throw new HubException("HTTP context is required.");
        }

        // 1. Render worker auth via X-API-Key (must match geek-video-worker strictly).
        if (http.Request.Headers.TryGetValue("X-API-Key", out var apiKeyValues))
        {
            var presented = apiKeyValues.ToString().Trim();
            var caller = string.IsNullOrEmpty(presented) ? null : ApiCallerKeys.Authenticate(presented);
            if (!string.Equals(caller, WorkerCallerName, StringComparison.Ordinal))
            {
                Context.Abort();
                throw new HubException("Invalid worker API key.");
            }

            await Groups.AddToGroupAsync(Context.ConnectionId, VideoLiveEvents.WorkersGroup, Context.ConnectionAborted).ConfigureAwait(false);
            await base.OnConnectedAsync().ConfigureAwait(false);
            return;
        }

        // 2. Browser client auth via single-use ticket (?ticket=..., ?access_token=..., or Authorization: Bearer ...).
        var rawTicket = ExtractTicket(http.Request);
        var ticket = tickets.Redeem(rawTicket);
        if (ticket is null)
        {
            Context.Abort();
            throw new HubException("The live ticket is missing, expired, or already used.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, VideoLiveEvents.WorkspaceGroup(ticket.WorkspaceId), Context.ConnectionAborted)
            .ConfigureAwait(false);

        if (http.Request.Query.TryGetValue("lastSeq", out var seqValues)
            && long.TryParse(seqValues.ToString(), out var lastSeq)
            && Clients?.Caller is { } callerProxy)
        {
            var missed = events.Since(ticket.WorkspaceId, lastSeq);
            if (missed is null)
            {
                await callerProxy.SendAsync("Resync", Context.ConnectionAborted).ConfigureAwait(false);
            }
            else
            {
                foreach (var evt in missed)
                    await callerProxy.SendAsync(evt.Name, evt, Context.ConnectionAborted).ConfigureAwait(false);
            }
        }

        await base.OnConnectedAsync().ConfigureAwait(false);
    }

    private static string? ExtractTicket(HttpRequest request)
    {
        var explicitTicket = request.Query["ticket"].ToString();
        if (!string.IsNullOrWhiteSpace(explicitTicket))
            return explicitTicket;

        var accessToken = request.Query["access_token"].ToString();
        if (!string.IsNullOrWhiteSpace(accessToken))
            return accessToken;

        if (request.Headers.TryGetValue("Authorization", out var authValues))
        {
            var auth = authValues.ToString();
            if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return auth["Bearer ".Length..].Trim();
        }

        return null;
    }
}
