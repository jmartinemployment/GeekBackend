using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 2.6: a staff order's warnings.</summary>
public class CateringPhoneOrderTests
{
    private static readonly DateTime Now = new(2026, 12, 14, 15, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void An_item_inside_its_lead_time_warns()
    {
        var warnings = CateringOrderWarnings.For(Now, Now.AddHours(20), [("Lomo Saltado tray", 1440), ("Chicha", 60)], null, 40,
            CateringServiceStyles.Pickup, false, 0, null);
        var warning = Assert.Single(warnings);
        Assert.Equal(CateringOrderWarnings.LeadTime, warning.Code);
        Assert.Equal("Inside the 24-hour lead time for Lomo Saltado tray.", warning.Message);
    }

    [Fact]
    public void The_caps_count_this_order()
    {
        var day = new CateringCapacity(Guid.NewGuid(), new DateOnly(2026, 12, 18), 220, 250, 11, 12);
        var warnings = CateringOrderWarnings.For(Now, Now.AddDays(4), [], day, 40, CateringServiceStyles.Pickup, false, 0, null);
        Assert.Equal([CateringOrderWarnings.GuestCap], warnings.Select(w => w.Code));
        Assert.Equal("Over the daily guest cap: 260 of 250 guests.", warnings[0].Message);
        var full = day with { Jobs = 12 };
        Assert.Contains(CateringOrderWarnings.For(Now, Now.AddDays(4), [], full, 1, CateringServiceStyles.Pickup, false, 0, null),
            w => w.Code == CateringOrderWarnings.JobCap);
    }

    [Fact]
    public void A_delivery_without_a_zone_or_under_its_minimum_warns()
    {
        Assert.Equal([CateringOrderWarnings.OutsideZone],
            CateringOrderWarnings.For(Now, Now.AddDays(4), [], null, 10, CateringServiceStyles.DropOff, false, 5000, null).Select(w => w.Code));
        Assert.Equal([CateringOrderWarnings.ZoneMinimum],
            CateringOrderWarnings.For(Now, Now.AddDays(4), [], null, 10, CateringServiceStyles.DropOff, true, 5000, 15000).Select(w => w.Code));
        Assert.Empty(CateringOrderWarnings.For(Now, Now.AddDays(4), [], null, 10, CateringServiceStyles.DropOff, true, 15000, 15000));
    }

    [Theory]
    [InlineData(1440, "24-hour")]
    [InlineData(4320, "3-day")]
    [InlineData(120, "2-hour")]
    [InlineData(90, "90-minute")]
    public void Lead_times_read_in_words(int minutes, string expected) => Assert.Equal(expected, CateringOrderWarnings.Duration(minutes));
}
