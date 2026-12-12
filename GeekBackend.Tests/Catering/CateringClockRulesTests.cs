using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 1.2: the rules that derive a job's clocks are kept per location and per zone, and an unset rule stays unset.</summary>
public class CateringClockRulesTests
{
    private static (CateringMenuRepository Store, CateringDbContext Db, Guid LocationId, Guid ZoneId) Seeded()
    {
        var business = Guid.NewGuid();
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, CateringTenant.For(business));
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Kitchen", TimeZone = "America/New_York" };
        var zone = new CateringDeliveryZoneRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Downtown" };
        db.Locations.Add(location);
        db.DeliveryZones.Add(zone);
        db.SaveChanges();
        return (new CateringMenuRepository(db), db, location.Id, zone.Id);
    }

    [Fact]
    public async Task A_location_keeps_its_buffer_and_serve_times_and_reads_them_back()
    {
        var (store, _, locationId, _) = Seeded();
        var write = await store.UpdateLocationClocksAsync(locationId, 0, new(15, new Dictionary<string, int> { ["drop_off"] = 90, ["buffet"] = 120 }));
        Assert.True(write.IsSuccess, write.Error);
        var location = (await store.ListLocationsAsync()).Value!.Single();
        Assert.Equal(15, location.LoadingBufferMinutes);
        Assert.Equal(90, location.ServeMinutes!["drop_off"]);
        Assert.False(location.ServeMinutes.ContainsKey("plated"));
    }

    [Fact]
    public async Task An_unset_buffer_stays_unset_and_nothing_is_assumed()
    {
        var (store, _, locationId, _) = Seeded();
        Assert.True((await store.UpdateLocationClocksAsync(locationId, 0, new(null, null))).IsSuccess);
        var location = (await store.ListLocationsAsync()).Value!.Single();
        Assert.Null(location.LoadingBufferMinutes);
        Assert.Empty(location.ServeMinutes!);
    }

    [Theory]
    [InlineData(-1, "drop_off", 90)]
    [InlineData(15, "banquet", 90)]
    [InlineData(15, "drop_off", 0)]
    [InlineData(15, "drop_off", 1441)]
    public async Task Out_of_range_rules_and_unknown_service_styles_are_refused(int buffer, string style, int minutes)
    {
        var (store, _, locationId, _) = Seeded();
        var write = await store.UpdateLocationClocksAsync(locationId, 0, new(buffer, new Dictionary<string, int> { [style] = minutes }));
        Assert.Equal(CateringFailureCodes.InvalidRequest, write.ErrorCode);
    }

    [Fact]
    public async Task A_zone_keeps_its_travel_minutes_and_can_clear_them()
    {
        var (store, _, locationId, zoneId) = Seeded();
        Assert.Equal(25, (await store.UpdateZoneAsync(zoneId, new(25))).Value!.TravelMinutes);
        Assert.Equal(25, (await store.ListZonesAsync(locationId)).Value!.Single().TravelMinutes);
        Assert.Null((await store.UpdateZoneAsync(zoneId, new(null))).Value!.TravelMinutes);
        Assert.Equal(CateringFailureCodes.InvalidRequest, (await store.UpdateZoneAsync(zoneId, new(-5))).ErrorCode);
    }
}
