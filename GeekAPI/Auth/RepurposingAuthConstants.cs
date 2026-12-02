namespace GeekAPI.Auth;

/// <summary>
/// The scope guarding Geek-Social-v2's routes and hub (api/repurposing/*, /hubs/repurpose). GeekOAuth issues tokens for every Geek
/// app and GeekAPI does not validate audience, so the scope is what says this caller signed in to Geek-Social-v2. GeekOAuth's
/// geek-social-v2 client asks for it. A token without it gets 403.
/// </summary>
public static class RepurposingAuthConstants
{
    public const string ManageScope = "geek-social-v2.manage";

    /// <summary>The authorization policy name. Registered in Program.cs.</summary>
    public const string ManagePolicy = "RepurposingManage";
}
