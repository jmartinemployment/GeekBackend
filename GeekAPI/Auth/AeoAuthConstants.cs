using System.Security.Claims;

namespace GeekAPI.Auth;

/// <summary>
/// Authorization policy and role/claim helpers for <c>/api/aeo/*</c> and <c>/hubs/aeo-realtime</c>.
/// </summary>
public static class AeoAuthConstants
{
    public const string OperatorPolicy = "AeoOperator";

    private static readonly string[] AllowedRoles = ["operator", "admin", "superuser"];

    /// <summary>
    /// Returns true when the authenticated caller holds the <c>operator</c>, <c>admin</c>, or <c>superuser</c> role claim.
    /// </summary>
    public static bool IsOperatorOrAdmin(ClaimsPrincipal? user) =>
        user?.Claims.Any(static c =>
            c.Type is "role" or ClaimTypes.Role &&
            AllowedRoles.Contains(c.Value, StringComparer.OrdinalIgnoreCase)) == true;

    /// <summary>
    /// Extracts the GeekOAuth subject identifier (<c>sub</c> or <see cref="ClaimTypes.NameIdentifier"/>).
    /// </summary>
    public static string? GetOwnerUserId(ClaimsPrincipal? user)
    {
        var sub = user?.FindFirst("sub")?.Value
            ?? user?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return string.IsNullOrWhiteSpace(sub) ? null : sub.Trim();
    }
}
