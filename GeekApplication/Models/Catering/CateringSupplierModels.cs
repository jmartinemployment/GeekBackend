using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace GeekApplication.Models.Catering;

public static class CateringSupplierOrderingModes
{
    public const string Api = "api";
    public const string Edi = "edi";
    public const string EmailPo = "email_po";
    public const string CsvOrderGuide = "csv_order_guide";
    public const string Manual = "manual";

    public static bool IsKnown(string? mode) =>
        mode is Api or Edi or EmailPo or CsvOrderGuide or Manual;
}

public static class CateringPurchaseOrderStatuses
{
    public const string Draft = "draft";
    public const string Submitted = "submitted";
    public const string Acknowledged = "acknowledged";
    public const string Received = "received";
    public const string Cancelled = "cancelled";
}

public sealed record CateringSupplierTemplate(
    string Slug,
    string DisplayName,
    string Category,
    string OrderingMode,
    string? WebsiteUrl,
    IReadOnlyList<string> RequiredFields,
    string? DeliveryNotes,
    bool Active);

public sealed record SupplierOnlineReadiness(
    bool Ready,
    IReadOnlyList<string> MissingFields,
    IReadOnlyList<string> Errors);

public sealed record CateringPortalSupplier(
    Guid Id,
    string? TemplateSlug,
    string DisplayName,
    string OrderingMode,
    string? AccountNumber,
    string? OrderEndpointUrl,
    string? OrderEmail,
    string? ShipToAddress,
    IReadOnlyList<string> DeliveryDays,
    string? CutoffTime,
    int MinimumOrderCents,
    bool HasCredentials,
    bool OnlineOrderingEnabled,
    string? AccountingVendorId,
    SupplierOnlineReadiness Readiness,
    DateTime UpdatedAt);

public sealed record SavePortalSupplierCommand(
    string? TemplateSlug,
    string DisplayName,
    string OrderingMode,
    string? AccountNumber,
    string? OrderEndpointUrl,
    string? OrderEmail,
    string? ShipToAddress,
    IReadOnlyList<string>? DeliveryDays,
    string? CutoffTime,
    int MinimumOrderCents,
    string? ApiCredentialsPlain = null,
    string? CredentialsSealed = null,
    bool OnlineOrderingEnabled = false,
    string? AccountingVendorId = null);

public sealed record CateringSupplierProduct(
    Guid Id,
    Guid PortalSupplierId,
    string Sku,
    string Name,
    string PackSize,
    string Unit,
    int CasePriceCents,
    IReadOnlyList<string> Allergens,
    IReadOnlyList<string> MayContainAllergens,
    bool InStock,
    DateTime LastSyncedAt);

public sealed record UpsertSupplierProductCommand(
    string Sku,
    string Name,
    string PackSize,
    string Unit,
    int CasePriceCents,
    IReadOnlyList<string>? Allergens = null,
    IReadOnlyList<string>? MayContainAllergens = null,
    bool InStock = true);

public sealed record CateringIngredient(
    Guid Id,
    string Name,
    string DefaultUnit,
    Guid? PreferredSupplierProductId,
    decimal YieldPercent,
    decimal ParLevel,
    IReadOnlyList<string> Allergens,
    IReadOnlyList<string> MayContainAllergens,
    int UnitCostCents,
    DateTime UpdatedAt);

public sealed record SaveCateringIngredientCommand(
    string Name,
    string DefaultUnit,
    Guid? PreferredSupplierProductId,
    decimal YieldPercent,
    decimal ParLevel,
    IReadOnlyList<string>? Allergens,
    IReadOnlyList<string>? MayContainAllergens,
    int UnitCostCents);

public sealed record CateringRecipeIngredient(
    Guid Id,
    Guid CateringItemId,
    Guid IngredientId,
    string IngredientName,
    decimal QuantityPerServing,
    string Unit,
    int UnitCostCents,
    decimal YieldPercent,
    IReadOnlyList<string> Allergens,
    IReadOnlyList<string> MayContainAllergens,
    string? PrepNote);

public sealed record SaveRecipeIngredientInput(
    Guid IngredientId,
    decimal QuantityPerServing,
    string Unit,
    string? PrepNote = null);

public sealed record CateringItemCostingSummary(
    Guid CateringItemId,
    string ItemName,
    int MenuPriceCents,
    int FoodCostPerServingCents,
    decimal GrossMarginPercent,
    bool MarginAlert,
    IReadOnlyList<string> ContainsAllergens,
    IReadOnlyList<string> MayContainAllergens,
    IReadOnlyList<CateringRecipeIngredient> Ingredients);

public sealed record CateringPurchaseOrderLine(
    Guid Id,
    Guid? SupplierProductId,
    string Sku,
    string Description,
    decimal QuantityOrdered,
    decimal QuantityReceived,
    int UnitPriceCents,
    int? ReceivedUnitPriceCents);

public sealed record CateringPurchaseOrder(
    Guid Id,
    Guid PortalSupplierId,
    string SupplierName,
    string PoNumber,
    string Status,
    DateOnly RequestedDeliveryDate,
    int SubtotalCents,
    string? Notes,
    string? ExternalConfirmationId,
    string? AccountingBillId,
    DateTime? SubmittedAt,
    DateTime? ReceivedAt,
    DateTime CreatedAt,
    IReadOnlyList<CateringPurchaseOrderLine> Lines);

public sealed record CreatePurchaseOrderLineInput(
    Guid? SupplierProductId,
    string Sku,
    string Description,
    decimal QuantityOrdered,
    int UnitPriceCents);

public sealed record CreatePurchaseOrderCommand(
    Guid PortalSupplierId,
    DateOnly RequestedDeliveryDate,
    string? Notes,
    IReadOnlyList<CreatePurchaseOrderLineInput> Lines);

public sealed record ReceivePurchaseOrderLineInput(
    Guid LineId,
    decimal QuantityReceived,
    int? ReceivedUnitPriceCents = null);

public sealed record ReceivePurchaseOrderCommand(
    string? InvoiceNumber,
    int InvoiceTotalCents,
    string? Notes,
    IReadOnlyList<ReceivePurchaseOrderLineInput> Lines,
    string? ReceivedBy = null);

public sealed record CateringPurchaseOrderSubmissionResult(
    CateringPurchaseOrder Order,
    string Channel,
    string? ExternalConfirmationId);

public static partial class SupplierReadinessValidator
{
    [GeneratedRegex("^[^@\\s]+@[^@\\s]+\\.[^@\\s]+$")]
    private static partial Regex EmailPattern();

    public static bool IsSafeExternalHttpsUrl(string? raw, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Order endpoint URL is required.";
            return false;
        }
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            error = "Order endpoint URL must use https://.";
            return false;
        }
        var host = uri.DnsSafeHost.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(host) ||
            host == "localhost" ||
            host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal) ||
            host.EndsWith(".localhost", StringComparison.Ordinal))
        {
            error = "Order endpoint URL cannot point to localhost or private internal hosts.";
            return false;
        }
        if (IPAddress.TryParse(host, out var ip) && IsPrivateOrLoopback(ip))
        {
            error = "Order endpoint URL cannot point to a private, link-local, or loopback IP address.";
            return false;
        }
        return true;
    }

    public static bool IsPrivateOrLoopback(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 0) return true;
        }
        return false;
    }

    public static SupplierOnlineReadiness Evaluate(
        string orderingMode,
        string? accountNumber,
        string? orderEndpointUrl,
        string? orderEmail,
        string? shipToAddress,
        bool hasCredentials)
    {
        var missing = new List<string>();
        var errors = new List<string>();

        if (!CateringSupplierOrderingModes.IsKnown(orderingMode))
            errors.Add("Ordering mode is invalid.");

        if (string.IsNullOrWhiteSpace(shipToAddress))
            missing.Add("shipToAddress");

        if (orderingMode != CateringSupplierOrderingModes.Manual && string.IsNullOrWhiteSpace(accountNumber))
            missing.Add("accountNumber");

        switch (orderingMode)
        {
            case CateringSupplierOrderingModes.EmailPo:
                if (string.IsNullOrWhiteSpace(orderEmail))
                    missing.Add("orderEmail");
                else if (!EmailPattern().IsMatch(orderEmail.Trim()))
                    errors.Add("Order email address is not valid.");
                break;

            case CateringSupplierOrderingModes.CsvOrderGuide:
                if (string.IsNullOrWhiteSpace(orderEmail) && string.IsNullOrWhiteSpace(orderEndpointUrl))
                    missing.Add("orderEmail");
                if (!string.IsNullOrWhiteSpace(orderEmail) && !EmailPattern().IsMatch(orderEmail.Trim()))
                    errors.Add("Order email address is not valid.");
                if (!string.IsNullOrWhiteSpace(orderEndpointUrl) && !IsSafeExternalHttpsUrl(orderEndpointUrl, out var csvUrlErr))
                    errors.Add(csvUrlErr!);
                break;

            case CateringSupplierOrderingModes.Api:
            case CateringSupplierOrderingModes.Edi:
                if (string.IsNullOrWhiteSpace(orderEndpointUrl))
                    missing.Add("orderEndpointUrl");
                else if (!IsSafeExternalHttpsUrl(orderEndpointUrl, out var urlErr))
                    errors.Add(urlErr!);
                if (!hasCredentials)
                    missing.Add("apiCredentials");
                break;
        }

        var ready = orderingMode != CateringSupplierOrderingModes.Manual && missing.Count == 0 && errors.Count == 0;
        return new SupplierOnlineReadiness(ready, missing, errors);
    }
}

public static class CateringCostingAndAllergens
{
    public const decimal DefaultTargetMarginPercent = 65.0m;

    public static CateringItemCostingSummary Compute(
        Guid itemId,
        string itemName,
        int menuPriceCents,
        IReadOnlyList<CateringRecipeIngredient> ingredients,
        decimal targetMarginPercent = DefaultTargetMarginPercent)
    {
        decimal totalCost = 0m;
        var contains = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var mayContain = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ing in ingredients)
        {
            var yieldFactor = ing.YieldPercent <= 0 ? 1m : ing.YieldPercent / 100m;
            totalCost += (ing.QuantityPerServing * ing.UnitCostCents) / yieldFactor;
            foreach (var a in ing.Allergens)
                if (!string.IsNullOrWhiteSpace(a)) contains.Add(a.Trim());
            foreach (var m in ing.MayContainAllergens)
                if (!string.IsNullOrWhiteSpace(m) && !contains.Contains(m.Trim())) mayContain.Add(m.Trim());
        }

        // Remove anything from mayContain that is definitively in contains.
        mayContain.ExceptWith(contains);

        var costCents = (int)Math.Round(totalCost, MidpointRounding.AwayFromZero);
        var margin = menuPriceCents > 0
            ? Math.Round(((decimal)(menuPriceCents - costCents) / menuPriceCents) * 100m, 1)
            : 0m;

        return new CateringItemCostingSummary(
            itemId,
            itemName,
            menuPriceCents,
            costCents,
            margin,
            menuPriceCents > 0 && margin < targetMarginPercent,
            contains.ToList(),
            mayContain.ToList(),
            ingredients);
    }

    public static IReadOnlyList<UpsertSupplierProductCommand> ParseOrderGuideCsv(string csvText)
    {
        if (string.IsNullOrWhiteSpace(csvText)) return [];
        var lines = csvText.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var results = new List<UpsertSupplierProductCommand>();
        var start = 0;
        if (lines.Length > 0 && lines[0].Contains("sku", StringComparison.OrdinalIgnoreCase))
            start = 1;

        for (var i = start; i < lines.Length; i++)
        {
            var cols = lines[i].Split(',').Select(c => c.Trim().Trim('"')).ToArray();
            if (cols.Length < 2) continue;
            var sku = cols[0];
            var name = cols[1];
            if (string.IsNullOrWhiteSpace(sku) || string.IsNullOrWhiteSpace(name)) continue;
            var packSize = cols.Length > 2 && !string.IsNullOrWhiteSpace(cols[2]) ? cols[2] : "1 case";
            var unit = cols.Length > 3 && !string.IsNullOrWhiteSpace(cols[3]) ? cols[3] : "lb";
            var priceDollars = cols.Length > 4 && decimal.TryParse(cols[4].TrimStart('$'), out var p) ? Math.Max(0m, p) : 0m;
            var allergens = cols.Length > 5 && !string.IsNullOrWhiteSpace(cols[5])
                ? cols[5].Split([';', '|'], StringSplitOptions.RemoveEmptyEntries).Select(a => a.Trim()).ToList()
                : new List<string>();
            results.Add(new UpsertSupplierProductCommand(
                sku,
                name,
                packSize,
                unit,
                (int)Math.Round(priceDollars * 100m, MidpointRounding.AwayFromZero),
                allergens));
        }
        return results;
    }
}
