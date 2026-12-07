using System.Security.Claims;
using GeekApplication.Models.ContentCreator;

namespace GeekAPI.Services.ContentCreator.MultiAgent;

/// <summary>
/// Who may use the RAG library from Geek-Social-v2, and who is Content Creator's operator: whoever holds GeekOAuth's
/// <see cref="OperatorRole"/> role, given and taken on GeekOAuth's admin screen. It replaced the sealed setting
/// <c>REPURPOSING_RAG_OWNER_USER_ID</c>, which nobody could read back (Jeff, 7 Dec 2026: "use Geek-OAuth and get rid of this
/// hard-coded bullshit"). The library holds Jeff's own crawls; every other workspace uses <c>video</c> and <c>text</c> only.
/// <para>
/// A request reads the role from its token's <c>role</c> claims (GeekOAuth adds them when the app asks for the <c>roles</c> scope).
/// The run worker and the demo copy have no token: they read the workspace's operator mark (<c>Workspace.OperatorSince</c>), which
/// the workspace route sets from the token on every read, and pass it to <see cref="ViewerOf(Guid, bool)"/>.
/// </para>
/// </summary>
public sealed class RepurposingRagAccess(Func<ClaimsPrincipal?> person)
{
    /// <summary>GeekOAuth's role for it: a row in GeekOAuth's roles, given to accounts on its admin screen.</summary>
    public const string OperatorRole = "operator";

    /// <summary>The access of whoever is making the current request; outside a request (the worker) nobody holds the role.</summary>
    public RepurposingRagAccess(IHttpContextAccessor accessor) : this(() => accessor.HttpContext?.User)
    {
    }

    /// <summary>Whether this token's person holds the operator role.</summary>
    public static bool HoldsOperatorRole(ClaimsPrincipal? user) =>
        user?.Claims.Any(c => c.Type is "role" or ClaimTypes.Role && string.Equals(c.Value, OperatorRole, StringComparison.Ordinal)) == true;

    /// <summary>
    /// Whether <paramref name="userId"/> is the person making this request and holds the operator role. False for anyone else's id,
    /// and outside a request, where the caller reads the workspace's operator mark instead.
    /// </summary>
    public bool Allows(Guid userId)
    {
        var user = person();
        return userId != Guid.Empty && SubjectOf(user) == userId && HoldsOperatorRole(user);
    }

    /// <summary>The person as Content Creator sees them, for the person making this request (<see cref="Allows"/>).</summary>
    public GccViewer ViewerOf(Guid userId) => ViewerOf(userId, Allows(userId));

    /// <summary>
    /// The person as Content Creator sees them (<see cref="GccViewer"/>): an operator also sees the clients that have no owner, so an
    /// operator's viewer names themselves as the operator. The one place GeekAPI builds a viewer, so every question it asks
    /// GeekRepository about whose a thing is says the same.
    /// </summary>
    public static GccViewer ViewerOf(Guid userId, bool isOperator) => new(userId, isOperator && userId != Guid.Empty ? userId : null);

    private static Guid? SubjectOf(ClaimsPrincipal? user)
    {
        var sub = user?.FindFirstValue("sub") ?? user?.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(sub, out var id) ? id : null;
    }
}
