using System.Security.Claims;

namespace GeekAPI.Auth;

/// <summary>
/// Authorizes Geek-Video API calls (<c>/api/geek-video/*</c>) for Geek-Video's own client scope,
/// Content Creator's scope, or Geek-Social-v2's scope. Any other token gets 403.
/// </summary>
public static class VideoAuthConstants
{
    public const string ManageScope = "geek-video.manage";

    public static readonly IReadOnlyList<string> Scopes =
    [
        ManageScope,
        ContentCreatorAuthConstants.ManageScope,
        PublishingAuthConstants.ManageScope,
    ];

    public const string ManagePolicy = "VideoManage";

    public static bool Allows(ClaimsPrincipal user) =>
        user.Claims.Any(static claim =>
            (claim.Type is "scope" or "scp")
            && claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(static scope => Scopes.Contains(scope, StringComparer.Ordinal)));
}
