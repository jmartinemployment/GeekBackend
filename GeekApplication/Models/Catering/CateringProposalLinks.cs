using System.Security.Cryptography;
using System.Text;

namespace GeekApplication.Models.Catering;

/// <summary>The guest link for one proposal version. The raw token is 256 bits. Only its hash is stored.</summary>
public static class CateringProposalLinks
{
    public static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>A sent link (6.5, 6.6): the token, the first version offered, and the offer's versions and last moment.</summary>
public sealed record CateringProposalLink(
    string Token,
    Guid ProposalVersionId,
    int VersionNumber,
    Guid? LinkId = null,
    Guid? OfferId = null,
    IReadOnlyList<int>? VersionNumbers = null,
    DateTime? ExpiresAt = null);

public sealed record CateringOpenCommand(string Token);

public sealed record CateringPublicProposal(
    Guid ProposalVersionId,
    int VersionNumber,
    string Status,
    string? Refusal,
    int GuestCount,
    string ServiceStyle,
    string Venue,
    string? DietaryNotes,
    DateTime KitchenReadyAt,
    DateTime DriverPickupAt,
    DateTime DeliverByAt,
    DateTime ServeEndAt,
    uint BookingVersion,
    IReadOnlyList<CateringLine> Lines,
    CateringProposalMoney? Money = null,
    string? Terms = null,
    string? ClientNote = null,
    IReadOnlyList<CateringDietaryNeed>? DietaryNeeds = null);

/// <summary>
/// A sent proposal's money (1.6), from what was frozen on the version at Send: the food subtotal from its line prices, the delivery
/// fee, tax at the frozen rate on the food (null rate: no tax), the total, and the total per guest.
/// </summary>
public sealed record CateringProposalMoney(int SubtotalCents, int DeliveryFeeCents, int? TaxRatePpm, int TaxCents, int TotalCents, int PerGuestCents)
{
    public static CateringProposalMoney Of(IReadOnlyList<CateringLine> lines, int deliveryFeeCents, CateringChargeTaxes? chargeTaxes, int guestCount, CateringCharges? charges = null)
    {
        // Sprint 4.1 and 4.2: the same rules as the job and the invoice, with each line's own tax. "Subtotal" here is everything before
        // delivery and tax. TaxRatePpm stays null: a proposal can carry more than one tax.
        int? taxRatePpm = null;
        var money = CateringMoney.Of(lines, charges, deliveryFeeCents, chargeTaxes, taxExempt: false);
        var subtotal = money.SubtotalCents - money.DeliveryCents;
        var tax = money.TaxCents;
        var total = money.TotalCents;
        var perGuest = guestCount > 0 ? (int)Math.Round(total / (decimal)guestCount, MidpointRounding.AwayFromZero) : total;
        return new(subtotal, deliveryFeeCents, taxRatePpm, tax, total, perGuest);
    }
}
