using System.Security.Claims;

namespace GeekAPI.Controllers.Workspaces;

/// <summary>
/// Whether a sign-in is the demo account's: the GeekOAuth account <c>demo@geekatyourspot.com</c>, one for every Geek product, recognised
/// as OrderStack recognises it (<c>orderstack-catering</c> <c>web/src/lib/demo-account.ts</c>), by the token's email. Every GeekOAuth
/// client is granted the email scope and Geek-Social-v2 asks for it, so a token with no email is answered null, never read as "not the
/// demo". Only the workspace routes ask, to record the answer on the workspace; everything else reads <c>workspace.Demo</c>, because the
/// sender and the run worker have no sign-in (Geek-Social-v2 plans/screens.md, Stage 1 item 1).
/// </summary>
public static class DemoSignIn
{
    public const string Email = "demo@geekatyourspot.com";

    /// <summary>The refusal for a token that carries no email.</summary>
    public const string NoEmail =
        "Your sign-in carries no email, so GeekAPI cannot tell whether it is the demo account. Sign out and sign in again.";

    /// <summary>True for the demo account's sign-in, false for anyone else's, null when the token carries no email.</summary>
    public static bool? Of(ClaimsPrincipal user)
    {
        var email = user.FindFirstValue("email")?.Trim();
        if (string.IsNullOrEmpty(email)) return null;
        return string.Equals(email, Email, StringComparison.OrdinalIgnoreCase);
    }
}
