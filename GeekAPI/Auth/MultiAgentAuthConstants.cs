using System.Security.Claims;

namespace GeekAPI.Auth;

/// <summary>
/// Who may call Content Creator's multi-agent methods (api/geek-content-creator/agent-runs, drafts, ctas, rag-projects and media, the
/// workspace at api/workspace, and <c>JoinAgentRuns</c> on /hubs/workflow-realtime): a token carrying either Content Creator's scope
/// (<see cref="ContentCreatorAuthConstants.ManageScope"/>) or Geek-Social-v2's (<see cref="PublishingAuthConstants.ManageScope"/>), since
/// both apps are clients of these methods. Any other token gets 403.
/// </summary>
public static class MultiAgentAuthConstants
{
    /// <summary>The scopes, either of which is enough.</summary>
    public static readonly IReadOnlyList<string> Scopes = [ContentCreatorAuthConstants.ManageScope, PublishingAuthConstants.ManageScope];

    /// <summary>The authorization policy name. Registered in Program.cs.</summary>
    public const string ManagePolicy = "MultiAgentManage";

    /// <summary>
    /// Whether the token carries either scope. The scope claim arrives as one space-delimited string, so it is split and each member
    /// matched exactly.
    /// </summary>
    public static bool Allows(ClaimsPrincipal user) =>
        user.Claims.Any(static claim =>
            (claim.Type is "scope" or "scp")
            && claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(static scope => Scopes.Contains(scope, StringComparer.Ordinal)));
}
