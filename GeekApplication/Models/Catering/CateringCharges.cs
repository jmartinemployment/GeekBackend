using System.Text.Json;

namespace GeekApplication.Models.Catering;

/// <summary>A service charge (Sprint 4.1): a percent of the food after discount, with its label, taxed or not.</summary>
public sealed record CateringServiceCharge(string Label, int RatePpm, bool Taxable = true);

/// <summary>
/// A gratuity (Sprint 4.1): a percent of the food after discount. Separately stated and paid to staff, it is untaxed whatever Taxable
/// says; on the Geek-Accounting invoice it posts to the gratuity liability (P2.5), never to revenue.
/// </summary>
public sealed record CateringGratuity(string Label, int RatePpm, bool Taxable = false, bool SeparatelyStated = true, bool PaidToStaff = true)
{
    public bool IsTaxed => Taxable && !(SeparatelyStated && PaidToStaff);
}

/// <summary>A discount (Sprint 4.1): a percent or an amount off the food, taken before tax. Exactly one of the two is set.</summary>
public sealed record CateringDiscount(string Label, int? RatePpm = null, int? AmountCents = null);

/// <summary>A fee (Sprint 4.1): setup, staff, rentals; any number, each a fixed amount, taxed or not.</summary>
public sealed record CateringFee(string Label, int AmountCents, bool Taxable = true);

/// <summary>The charges on a job or a quote version (Sprint 4.1). Stored as jsonb; an empty set charges nothing.</summary>
public sealed record CateringCharges(
    CateringServiceCharge? ServiceCharge = null,
    CateringGratuity? Gratuity = null,
    CateringDiscount? Discount = null,
    IReadOnlyList<CateringFee>? Fees = null)
{
    public static readonly CateringCharges None = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ToJson(CateringCharges? charges) => JsonSerializer.Serialize(charges ?? None, Json);

    public static CateringCharges Of(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return None;
        try
        {
            return JsonSerializer.Deserialize<CateringCharges>(json, Json) ?? None;
        }
        catch (JsonException)
        {
            return None;
        }
    }

    /// <summary>The checked charges, or why they are refused.</summary>
    public static string? Check(CateringCharges? charges)
    {
        if (charges is null) return null;
        static bool Label(string? label) => !string.IsNullOrWhiteSpace(label) && label.Trim().Length <= 60;
        if (charges.ServiceCharge is { } s && (!Label(s.Label) || s.RatePpm is < 0 or > 1_000_000))
            return "A service charge needs a label and a percent from 0 to 100.";
        if (charges.Gratuity is { } g && (!Label(g.Label) || g.RatePpm is < 0 or > 1_000_000))
            return "A gratuity needs a label and a percent from 0 to 100.";
        if (charges.Discount is { } d)
        {
            if (!Label(d.Label)) return "A discount needs a label.";
            if ((d.RatePpm is null) == (d.AmountCents is null)) return "A discount is a percent or an amount, not both.";
            if (d.RatePpm is < 0 or > 1_000_000) return "A discount percent is from 0 to 100.";
            if (d.AmountCents is < 0) return "A discount amount cannot be negative.";
        }
        foreach (var fee in charges.Fees ?? [])
            if (!Label(fee.Label) || fee.AmountCents < 0) return "Each fee needs a label and an amount of zero or more.";
        if ((charges.Fees?.Count ?? 0) > 30) return "At most 30 fees.";
        return null;
    }
}

/// <summary>What a money line is: the food, a charge, a fee or the delivery fee.</summary>
public static class CateringMoneyLineKinds
{
    public const string Food = "food";
    public const string ServiceCharge = "service_charge";
    public const string Gratuity = "gratuity";
    public const string Fee = "fee";
    public const string Delivery = "delivery";
}

/// <summary>
/// One line as the invoice carries it (Sprint 4.1): quantity, unit price, a percent discount, its subtotal and its tax, computed the
/// way Geek-Accounting computes a sales invoice line, so catering's numbers and the invoice's agree to the cent.
/// </summary>
public sealed record CateringMoneyLine(
    string Kind,
    string Description,
    decimal Quantity,
    int UnitPriceCents,
    decimal DiscountPercent,
    int SubtotalCents,
    bool Taxed,
    int TaxCents,
    bool IsGratuity,
    Guid? CateringItemId = null,
    /// <summary>Sprint 4.2: the Geek-Accounting tax on this line, when taxed.</summary>
    string? TaxId = null);

/// <summary>A job's or quote's money, line by line and in total (Sprint 4.1).</summary>
public sealed record CateringMoneyBreakdown(
    IReadOnlyList<CateringMoneyLine> Lines,
    int FoodGrossCents,
    int DiscountCents,
    int FoodCents,
    int ServiceChargeCents,
    int GratuityCents,
    int FeesCents,
    int DeliveryCents,
    int TaxCents,
    int TotalCents)
{
    /// <summary>Everything before tax.</summary>
    public int SubtotalCents => TotalCents - TaxCents;
}

/// <summary>
/// The money rules (Sprint 4.1; taxes from Geek-Accounting, 4.2). Each food line carries the tax it was saved with; each charge takes
/// the tax the job's charges were saved with, when it is taxed at all. Food is the included lines; a discount applies the same percent to every food line (an amount becomes
/// that percent of the food); the service charge and gratuity are percents of the food after discount; fees are fixed. Each line's
/// subtotal and tax round half away from zero to the cent, line by line, exactly as Geek-Accounting's SalesInvoiceLine does
/// (PurchaseInvoiceLine.SubtotalOf and TaxOf). A tax-exempt customer, or no rate, taxes nothing.
/// </summary>
public static class CateringMoney
{
    public static CateringMoneyBreakdown Of(
        IEnumerable<CateringLine> lines,
        CateringCharges? charges,
        int deliveryFeeCents,
        CateringChargeTaxes? chargeTaxes,
        bool taxExempt)
    {
        charges ??= CateringCharges.None;
        chargeTaxes ??= CateringChargeTaxes.None;
        CateringTaxRef? Tax(CateringTaxRef? tax) => taxExempt || tax is not { Rate: > 0 } ? null : tax;
        var food = lines.Where(line => CateringLineStatuses.InTotal(line.Status)).ToList();
        var gross = food.Sum(line => (long)line.Quantity * line.UnitPriceCents);

        // Geek-Accounting keeps a line's discount percent to two decimals (its default decimal scale), so catering applies the same
        // rounded percent. An amount discount becomes the nearest such percent; DiscountCents is the discount actually taken.
        var discountPercent = Math.Round(charges.Discount switch
        {
            { RatePpm: int ppm } => ppm / 10_000m,
            { AmountCents: int cents } when gross > 0 => Math.Min(100m, cents * 100m / gross),
            _ => 0m,
        }, 2, MidpointRounding.AwayFromZero);

        var result = new List<CateringMoneyLine>();
        foreach (var line in food)
        {
            var subtotal = SubtotalOf(line.Quantity, line.UnitPriceCents, discountPercent);
            var tax = Tax(line.TaxId is { } id ? new CateringTaxRef(id, line.TaxRate) : null);
            result.Add(new CateringMoneyLine(CateringMoneyLineKinds.Food, line.Name, line.Quantity, line.UnitPriceCents, discountPercent, subtotal,
                tax is not null, tax is null ? 0 : TaxOf(subtotal, tax.Rate), false, line.CateringItemId, tax?.Id));
        }
        var foodNet = result.Sum(x => x.SubtotalCents);

        void Add(string kind, string label, int cents, CateringTaxRef? taxRef, bool gratuity = false)
        {
            if (cents <= 0) return;
            var tax = Tax(taxRef);
            result.Add(new CateringMoneyLine(kind, label.Trim(), 1, cents, 0, cents, tax is not null, tax is null ? 0 : TaxOf(cents, tax.Rate), gratuity,
                TaxId: tax?.Id));
        }
        if (charges.ServiceCharge is { } service)
            Add(CateringMoneyLineKinds.ServiceCharge, service.Label, Percent(foodNet, service.RatePpm), service.Taxable ? chargeTaxes.ServiceCharge : null);
        if (charges.Gratuity is { } gratuity)
            Add(CateringMoneyLineKinds.Gratuity, gratuity.Label, Percent(foodNet, gratuity.RatePpm), gratuity.IsTaxed ? chargeTaxes.Gratuity : null, gratuity: true);
        foreach (var fee in charges.Fees ?? [])
            Add(CateringMoneyLineKinds.Fee, fee.Label, fee.AmountCents, fee.Taxable ? chargeTaxes.Fees : null);
        Add(CateringMoneyLineKinds.Delivery, "Delivery", deliveryFeeCents, chargeTaxes.Delivery);

        int Sum(string kind) => result.Where(x => x.Kind == kind).Sum(x => x.SubtotalCents);
        var grossCents = checked((int)gross);
        var totalTax = result.Sum(x => x.TaxCents);
        return new CateringMoneyBreakdown(
            result,
            grossCents,
            grossCents - foodNet,
            foodNet,
            Sum(CateringMoneyLineKinds.ServiceCharge),
            Sum(CateringMoneyLineKinds.Gratuity),
            Sum(CateringMoneyLineKinds.Fee),
            Sum(CateringMoneyLineKinds.Delivery),
            totalTax,
            checked(result.Sum(x => x.SubtotalCents) + totalTax));
    }

    /// <summary>Geek-Accounting's PurchaseInvoiceLine.SubtotalOf, in cents.</summary>
    public static int SubtotalOf(decimal quantity, int unitPriceCents, decimal discountPercent)
    {
        var gross = quantity * unitPriceCents / 100m;
        var off = discountPercent > 0 ? gross * (discountPercent / 100m) : 0m;
        return (int)(Math.Round(gross - off, 2, MidpointRounding.AwayFromZero) * 100m);
    }

    /// <summary>Geek-Accounting's TaxOf (rate in percent), in cents.</summary>
    public static int TaxOf(int subtotalCents, decimal ratePercent) =>
        ratePercent > 0 ? (int)(Math.Round(subtotalCents / 100m * ratePercent / 100m, 2, MidpointRounding.AwayFromZero) * 100m) : 0;

    private static int Percent(int baseCents, int ratePpm) =>
        (int)Math.Round(baseCents * (decimal)ratePpm / 1_000_000m, 0, MidpointRounding.AwayFromZero);
}
