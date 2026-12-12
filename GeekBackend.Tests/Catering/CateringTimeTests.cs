using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 1.1: every board's day is the location's own local day.</summary>
public class CateringTimeTests
{
    private static readonly TimeZoneInfo NewYork = CateringTime.Zone("America/New_York");

    [Fact]
    public void A_miami_delivery_at_8pm_local_on_dec_18_falls_on_dec_18()
    {
        // 8:00 pm EST on Dec 18 is 01:00 UTC on Dec 19.
        var deliverBy = new DateTime(2026, 12, 19, 1, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateOnly(2026, 12, 18), CateringTime.LocalDate(deliverBy, NewYork));
        var (start, end) = CateringTime.LocalDay(new DateOnly(2026, 12, 18), NewYork);
        Assert.True(deliverBy >= start && deliverBy < end);
        Assert.Equal(new DateTime(2026, 12, 18, 5, 0, 0, DateTimeKind.Utc), start);
        Assert.Equal(new DateTime(2026, 12, 19, 5, 0, 0, DateTimeKind.Utc), end);
    }

    [Fact]
    public void A_daylight_saving_day_is_23_or_25_hours_long()
    {
        var (springStart, springEnd) = CateringTime.LocalDay(new DateOnly(2026, 3, 8), NewYork);
        Assert.Equal(TimeSpan.FromHours(23), springEnd - springStart);
        var (fallStart, fallEnd) = CateringTime.LocalDay(new DateOnly(2026, 11, 1), NewYork);
        Assert.Equal(TimeSpan.FromHours(25), fallEnd - fallStart);
    }

    [Theory]
    [InlineData("America/New_York", true)]
    [InlineData("Europe/London", true)]
    [InlineData("UTC", true)]
    [InlineData("Eastern Standard Time", false)]
    [InlineData("Mars/Olympus_Mons", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_iana_zones_are_accepted(string? zone, bool valid) =>
        Assert.Equal(valid, CateringTime.IsValidZone(zone));
}
