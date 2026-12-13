using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 5.1 and 5.2: ordering settings and the storefront's slots with their reasons; 5.9: phone-order warnings.</summary>
public class CateringOrderingTests
{
    private static readonly TimeZoneInfo Miami = CateringTime.Zone("America/New_York");
    private static readonly Guid Location = Guid.NewGuid();

    // Mon Dec 14 2026, 10:00 am in Miami.
    private static readonly DateTime Now = new(2026, 12, 14, 15, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Friday = new(2026, 12, 18);

    private static DateTime At(DateOnly day, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(hour, minute)), Miami);

    private static CateringSlotDay Slots(CateringOrderingSettings settings, DateOnly day, bool delivery = true,
        IReadOnlyList<CateringSlotLoad>? loads = null, int orderCents = 0, DateTime? now = null) =>
        CateringSlots.For(Location, settings, day, Miami, now ?? Now, delivery, loads ?? [], orderCents);

    [Fact]
    public void The_stated_defaults_give_half_hour_slots_from_ten_to_seven()
    {
        var day = Slots(CateringOrderingSettings.Default, Friday);
        Assert.Equal("10:00", day.Slots[0].Time);
        Assert.Equal("19:00", day.Slots[^1].Time);
        Assert.Equal(19, day.Slots.Count);
        Assert.All(day.Slots, s => Assert.True(s.Open));
        Assert.Equal(At(Friday, 11, 30), day.Slots.Single(s => s.Time == "11:30").StartsAt);
    }

    [Fact]
    public void A_slot_inside_the_lead_time_is_closed_with_that_reason()
    {
        // A minute past 10:00 am Monday: Tuesday 10:00 is under 24 hours away, 10:30 is not.
        var day = Slots(CateringOrderingSettings.Default, new DateOnly(2026, 12, 15), now: Now.AddMinutes(1));
        var ten = day.Slots.Single(s => s.Time == "10:00");
        Assert.Equal((false, "Needs 24 hours' notice", CateringSlots.Notice), (ten.Open, ten.Reason, ten.Code));
        Assert.True(day.Slots.Single(s => s.Time == "10:30").Open);
    }

    [Fact]
    public void A_blocked_day_closes_every_slot_with_its_reason()
    {
        var settings = new CateringOrderingSettings(BlockedDays: [new CateringBlockedDay(Friday, "holiday")]);
        var day = Slots(settings, Friday);
        Assert.Equal("Closed: holiday", day.Closed);
        Assert.All(day.Slots, s => Assert.Equal(("Closed: holiday", false), (s.Reason, s.Open)));
    }

    [Fact]
    public void A_full_slot_is_listed_closed_and_reads_Full()
    {
        var settings = new CateringOrderingSettings(CapacityKind: CateringOrderingSettings.Orders, CapacityPerSlot: 2);
        var loads = new[] { new CateringSlotLoad(At(Friday, 11, 30), 50_00), new CateringSlotLoad(At(Friday, 11, 45), 80_00) };
        var slot = Slots(settings, Friday, loads: loads).Slots.Single(s => s.Time == "11:30");
        Assert.Equal((false, "Full", CateringSlots.Full, true), (slot.Open, slot.Reason, slot.Code, slot.Full));
        Assert.True(Slots(settings, Friday, loads: loads).Slots.Single(s => s.Time == "12:00").Open);
    }

    [Fact]
    public void A_dollars_cap_closes_a_slot_this_cart_would_overfill()
    {
        var settings = new CateringOrderingSettings(CapacityKind: CateringOrderingSettings.Dollars, CapacityPerSlot: 1_000_00);
        var loads = new[] { new CateringSlotLoad(At(Friday, 12), 700_00) };
        Assert.True(Slots(settings, Friday, loads: loads, orderCents: 300_00).Slots.Single(s => s.Time == "12:00").Open);
        Assert.Equal("Full", Slots(settings, Friday, loads: loads, orderCents: 300_01).Slots.Single(s => s.Time == "12:00").Reason);
    }

    [Fact]
    public void Delivery_hours_close_a_delivery_but_not_a_pickup()
    {
        var settings = new CateringOrderingSettings(DeliveryFrom: new TimeOnly(11, 0), DeliveryUntil: new TimeOnly(14, 0));
        Assert.Equal("Outside delivery hours", Slots(settings, Friday).Slots.Single(s => s.Time == "10:30").Reason);
        Assert.True(Slots(settings, Friday, delivery: false).Slots.Single(s => s.Time == "10:30").Open);
    }

    [Fact]
    public void A_cut_off_closes_the_day_once_it_passes_and_names_when()
    {
        // Orders for Friday close Wednesday 2:00 pm.
        var settings = new CateringOrderingSettings(Cutoffs: [new CateringCutoff(DayOfWeek.Friday, DayOfWeek.Wednesday, new TimeOnly(14, 0))]);
        Assert.Equal(At(new DateOnly(2026, 12, 16), 14), CateringSlots.CutoffFor(settings, Friday, Miami));
        Assert.True(Slots(settings, Friday).Slots[0].Open);
        var late = Slots(settings, Friday, now: At(new DateOnly(2026, 12, 16), 14, 1)).Slots[0];
        Assert.Equal("Orders closed Wed 2:00 pm", late.Reason);
    }

    [Fact]
    public void Settings_refuse_what_cannot_work()
    {
        Assert.Null(CateringOrderingSettings.Check(CateringOrderingSettings.Default));
        Assert.NotNull(CateringOrderingSettings.Check(new CateringOrderingSettings(SlotMinutes: 7)));
        Assert.NotNull(CateringOrderingSettings.Check(new CateringOrderingSettings(CapacityKind: "guests", CapacityPerSlot: 3)));
        Assert.NotNull(CateringOrderingSettings.Check(new CateringOrderingSettings(CapacityKind: CateringOrderingSettings.Orders)));
        Assert.NotNull(CateringOrderingSettings.Check(new CateringOrderingSettings(OnlineStyles: [])));
        Assert.NotNull(CateringOrderingSettings.Check(new CateringOrderingSettings(BlockedDays: [new CateringBlockedDay(Friday, " ")])));
    }

    [Fact]
    public void Only_pickup_and_drop_off_are_online_until_the_business_turns_more_on()
    {
        Assert.True(CateringOrderingSettings.Default.OffersOnline(CateringServiceStyles.Pickup));
        Assert.True(CateringOrderingSettings.Default.OffersOnline(CateringServiceStyles.DropOff));
        Assert.False(CateringOrderingSettings.Default.OffersOnline(CateringServiceStyles.Buffet));
        Assert.Contains("quote", CateringGuestOrders.StyleNotOnline(CateringServiceStyles.DropOff), StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_round_trip_through_json_with_weekday_names()
    {
        var settings = new CateringOrderingSettings(Cutoffs: [new CateringCutoff(DayOfWeek.Monday, DayOfWeek.Friday, new TimeOnly(14, 0))],
            BlockedDays: [new CateringBlockedDay(Friday, "holiday")], AutoAcceptLimitCents: 500_00);
        var json = CateringOrderingSettings.ToJson(settings);
        Assert.Contains("\"monday\"", json, StringComparison.OrdinalIgnoreCase);
        var back = CateringOrderingSettings.FromJson(json);
        Assert.Equal(settings.CutoffRules, back.CutoffRules);
        Assert.Equal(settings.Blocked, back.Blocked);
        Assert.Equal(500_00, back.AutoAcceptLimitCents);
        Assert.Equal(CateringOrderingSettings.Default, CateringOrderingSettings.FromJson("{}") with { });
    }

    [Fact]
    public void A_phone_order_on_a_blocked_day_or_in_a_full_slot_warns()
    {
        var blocked = Slots(new CateringOrderingSettings(BlockedDays: [new CateringBlockedDay(Friday, "holiday")]), Friday, delivery: false);
        var day = new CateringCapacity(Location, Friday, 0, null, 0, null, blocked);
        Assert.Equal([CateringOrderWarnings.BlockedDay],
            CateringOrderWarnings.For(Now, At(Friday, 11, 30), [], day, 10, CateringServiceStyles.Pickup, false, 0, null).Select(w => w.Code));

        var capped = new CateringOrderingSettings(CapacityKind: CateringOrderingSettings.Orders, CapacityPerSlot: 1);
        var full = Slots(capped, Friday, delivery: false, loads: [new CateringSlotLoad(At(Friday, 11, 30), 10_00)]);
        var warnings = CateringOrderWarnings.For(Now, At(Friday, 11, 40), [], day with { Slots = full }, 10, CateringServiceStyles.Pickup, false, 0, null);
        var warning = Assert.Single(warnings);
        Assert.Equal((CateringOrderWarnings.SlotFull, "The 11:30 am slot is full."), (warning.Code, warning.Message));
    }
}
