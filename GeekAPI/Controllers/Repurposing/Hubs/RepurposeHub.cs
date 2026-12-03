using System.Security.Claims;
using GeekAPI.Auth;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Controllers.Repurposing.Hubs;

/// <summary>
/// Geek-Social-v2's live updates at <c>/hubs/repurpose</c>. The server only sends: WorkflowProgressUpdated and MediaStored, each one
/// object of ids and states, never text; a post's changes are Publishing's, on its own hub. The app reads what changed through api/repurposing/*. A
/// connection joins the group of the tenant its signed-in person owns, and a message goes to that group alone, so one tenant never
/// hears about another's work. A person with no tenant yet is refused, so the screen shows the failure instead of sitting quiet.
/// </summary>
[Authorize(Policy = RepurposingAuthConstants.ManagePolicy)]
public sealed class RepurposeHub(IRepurposingTenantStore tenants, ILogger<RepurposeHub> logger) : Hub
{
    public const string Path = "/hubs/repurpose";

    /// <summary>The SignalR group of one tenant's connections.</summary>
    public static string TenantGroup(Guid tenantId) => $"tenant:{tenantId:N}";

    public override async Task OnConnectedAsync()
    {
        var subject = Context.User?.FindFirstValue("sub") ?? Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(subject, out var owner) || owner == Guid.Empty)
            throw new HubException("The token's subject is not a user id.");

        var tenant = await tenants.GetByOwnerAsync(owner, Context.ConnectionAborted).ConfigureAwait(false);
        if (!tenant.IsSuccess)
        {
            if (tenant.ErrorCode != RepurposingFailureCodes.NotFound)
                logger.LogError("Geek-Social-v2 could not find the tenant for a live connection: {Code}. {Error}", tenant.ErrorCode, tenant.Error);
            throw new HubException(tenant.ErrorCode == RepurposingFailureCodes.NotFound
                ? "Create your Geek-Social-v2 workspace before connecting."
                : "Geek-Social-v2 could not find your workspace just now. Try again.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, TenantGroup(tenant.Value!.Id)).ConfigureAwait(false);
        await base.OnConnectedAsync().ConfigureAwait(false);
    }
}
