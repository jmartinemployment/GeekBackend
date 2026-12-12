using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 1.4: a guest order gets its zone from the ZIP and its clocks from the location's rules; a missing rule refuses it.</summary>
public class CateringGuestOrderTests
{
    private static readonly Guid Item = Guid.NewGuid();
    private static readonly DateTime NoonUtc = new(2026, 12, 18, 17, 0, 0, DateTimeKind.Utc);

    private static CateringLocation Location(int? buffer = 15, Dictionary<string, int>? serve = null) =>
        new(Guid.NewGuid(), "Miami", null, null, 1, "America/New_York", buffer,
            serve ?? new Dictionary<string, int> { ["drop_off"] = 90, ["pickup"] = 30 });

    private static CateringDeliveryZone Brickell(Guid location, int? travel = 30) =>
        new(Guid.NewGuid(), location, "Brickell", 15000, 2500, travel, ["33130", "33131"]);

    private static CateringGuestOrderCommand Order(bool delivery, string? zip = "33131-1234") =>
        new(Guid.Empty, delivery, "1200 Brickell Ave", zip, NoonUtc, 40, [new(Item, null)], "Ana", "ana@example.com", null, null);

    [Fact]
    public void A_delivery_finds_its_zone_by_zip_and_derives_its_clocks()
    {
        var location = Location();
        var zone = Brickell(location.Id);
        var (command, refusal) = CateringGuestOrders.ToEvent(Order(delivery: true), location, [zone]);
        Assert.Null(refusal);
        Assert.Equal(CateringServiceStyles.DropOff, command!.ServiceStyle);
        Assert.Equal(zone.Id, command.DeliveryZoneId);
        Assert.Equal("1200 Brickell Ave, 33131", command.Venue);
        Assert.Equal(NoonUtc, command.DeliverByAt);
        Assert.Equal(NoonUtc.AddMinutes(-30), command.DriverPickupAt);
        Assert.Equal(NoonUtc.AddMinutes(-45), command.KitchenReadyAt);
        Assert.Equal(NoonUtc.AddMinutes(90), command.ServeEndAt);
    }

    [Fact]
    public void A_pickup_needs_no_zone_and_its_driver_pickup_is_its_time()
    {
        var (command, refusal) = CateringGuestOrders.ToEvent(Order(delivery: false, zip: null), Location(buffer: 0), []);
        Assert.Null(refusal);
        Assert.Equal(CateringServiceStyles.Pickup, command!.ServiceStyle);
        Assert.Null(command.DeliveryZoneId);
        Assert.Equal("Pickup at Miami", command.Venue);
        Assert.Equal(NoonUtc, command.DriverPickupAt);
        Assert.Equal(NoonUtc, command.KitchenReadyAt);
        Assert.Equal(NoonUtc.AddMinutes(30), command.ServeEndAt);
    }

    [Fact]
    public void A_zip_no_zone_serves_is_refused_in_words()
    {
        var location = Location();
        Assert.Equal(CateringGuestOrders.NoZone, CateringGuestOrders.ToEvent(Order(delivery: true, zip: "33139"), location, [Brickell(location.Id)]).Refusal);
    }

    [Fact]
    public void A_rule_the_order_needs_that_is_unset_refuses_it_and_an_explicit_zero_does_not()
    {
        var location = Location();
        Assert.Equal(CateringGuestOrders.NotOpen, CateringGuestOrders.ToEvent(Order(true), location, [Brickell(location.Id, travel: null)]).Refusal);
        Assert.Equal(CateringGuestOrders.NotOpen, CateringGuestOrders.ToEvent(Order(true), Location(buffer: null), [Brickell(location.Id)]).Refusal);
        Assert.Equal(CateringGuestOrders.NotOpen,
            CateringGuestOrders.ToEvent(Order(false), Location(serve: new() { ["drop_off"] = 90 }), []).Refusal);
        Assert.Null(CateringGuestOrders.ToEvent(Order(true), location, [Brickell(location.Id, travel: 0)]).Refusal);
        // A pickup does not need any zone's travel minutes.
        Assert.Null(CateringGuestOrders.ToEvent(Order(false), location, [Brickell(location.Id, travel: null)]).Refusal);
    }
}
