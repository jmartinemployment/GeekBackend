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

    /// <summary>Predefined sandboxed Demonstration role scoped to the Demo caterer portal.</summary>
    public const string DemoScope = "catering.demo";

    /// <summary>Host-level GeekOAuth platform roles with cross-portal SuperUser authority.</summary>
    public const string SuperUserRole = "superuser";
    public const string PlatformAdminRole = "admin";

    /// <summary>The header every staff request carries: the business it acts for.</summary>
    public const string BusinessHeader = "X-Catering-Business";

    /// <summary>The header the proxy sets from a custom DNN Parent Portal Alias Host (e.g., order.xyzcatering.com).</summary>
    public const string PortalAliasHeader = "X-Catering-Portal-Alias";

    public const string SuperUserPolicy = "CateringSuperUser";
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
