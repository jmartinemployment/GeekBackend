namespace GeekApplication.Models.Catering;

public static class CateringFailureCodes
{
    public const string NotFound = "not_found";
    public const string InvalidRequest = "invalid_request";
    public const string Conflict = "conflict";
    public const string StoreUnavailable = "store_unavailable";
    /// <summary>The business has not connected Geek-Accounting, where its customers live (P2.3). GeekAPI answers 412.</summary>
    public const string NotConnected = "not_connected";
}
