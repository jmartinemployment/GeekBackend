namespace GeekAPI.Auth;

/// <summary>
/// Geek-Cater's four role scopes (P1.2). A person holds them per business. GeekAPI checks the one a route needs against the
/// caller's membership of the business named in X-Catering-Business, on every request. catering.admin may do everything the others may.
/// </summary>
public static class CateringAuthConstants
{
    public const string AdminScope = "catering.admin";
    public const string SalesScope = "catering.sales";
    public const string KitchenScope = "catering.kitchen";
    public const string DriverScope = "catering.driver";

    /// <summary>A client of the business: orders from it and sees only their own account. Never satisfies a staff policy.</summary>
    public const string ClientScope = "catering.client";

    /// <summary>The header every staff request carries: the business it acts for.</summary>
    public const string BusinessHeader = "X-Catering-Business";

    public const string AdminPolicy = "CateringAdmin";
    public const string SalesPolicy = "CateringSales";
    public const string KitchenPolicy = "CateringKitchen";
    public const string DriverPolicy = "CateringDriver";
    public const string ClientPolicy = "CateringClient";

    /// <summary>
    /// What sales and kitchen share: reading jobs, the calendar's jobs, the menu, and locations, and moving a job through production
    /// (the kitchen releases it to the driver). Every other job write is sales; menu and location writes are admin.
    /// </summary>
    public const string SalesOrKitchenPolicy = "CateringSalesOrKitchen";

    /// <summary>
    /// The production controller's class-level floor: kitchen or driver. Each of its actions also names kitchen or driver, and ASP.NET
    /// requires both, so a class policy must never be stricter than an action's.
    /// </summary>
    public const string KitchenOrDriverPolicy = "CateringKitchenOrDriver";

    /// <summary>Any of the four scopes in the active business: the live ticket, which then opens only that person's channels.</summary>
    public const string AnyStaffPolicy = "CateringAnyStaff";
}
