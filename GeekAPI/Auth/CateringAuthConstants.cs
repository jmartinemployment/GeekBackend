namespace GeekAPI.Auth;

/// <summary>
/// The scope guarding OrderStack Catering. GeekOAuth issues tokens for every Geek app and GeekAPI
/// does not validate audience, so the scope is what says this caller may edit the catering menu.
/// A token without it gets 403.
/// </summary>
public static class CateringAuthConstants
{
    public const string ManageScope = "catering.manage";

    /// <summary>The authorization policy name. Registered in Program.cs.</summary>
    public const string ManagePolicy = "CateringManage";
}
