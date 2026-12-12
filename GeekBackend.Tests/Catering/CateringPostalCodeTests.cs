using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 1.4: a guest's address finds its zone by postal code, and a code belongs to at most one zone at a location.</summary>
public class CateringPostalCodeTests
{
    [Theory]
    [InlineData("33131", "33131")]
    [InlineData(" 33131-1234 ", "33131")]
    [InlineData("331311234", "33131")]
    [InlineData("m5v  2t6", "M5V 2T6")]
    [InlineData("SW1A 1AA", "SW1A 1AA")]
    [InlineData("", null)]
    [InlineData("3", null)]
    [InlineData("33131!", null)]
    public void A_code_is_normalized_and_a_zip_plus_four_matches_its_five_digits(string raw, string? expected) =>
        Assert.Equal(expected, CateringPostalCodes.Normalize(raw));

    [Fact]
    public void A_typed_list_splits_on_commas_semicolons_and_lines_and_names_a_bad_entry()
    {
        Assert.Equal(["33131", "33130", "33129"], CateringPostalCodes.ParseList(["33131, 33130;\n33129", "33131-0001"]).Codes);
        Assert.Equal("\"33x!\" is not a postal code.", CateringPostalCodes.ParseList(["33131, 33x!"]).Error);
    }

    private static (CateringMenuRepository Store, Guid LocationId, Guid Brickell, Guid Grove) Seeded()
    {
        var db = new CateringDbContext(
            new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            CateringTenant.For(Guid.NewGuid()));
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York" };
        var brickell = new CateringDeliveryZoneRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Brickell" };
        var grove = new CateringDeliveryZoneRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Coconut Grove" };
        db.Locations.Add(location);
        db.DeliveryZones.AddRange(brickell, grove);
        db.SaveChanges();
        return (new CateringMenuRepository(db), location.Id, brickell.Id, grove.Id);
    }

    [Fact]
    public async Task A_zone_keeps_its_codes_and_a_code_cannot_serve_two_zones_at_a_location()
    {
        var (store, locationId, brickell, grove) = Seeded();
        var saved = await store.UpdateZoneAsync(brickell, new(20, ["33131", "33130-4400"]));
        Assert.True(saved.IsSuccess, saved.Error);
        Assert.Equal(["33130", "33131"], saved.Value!.PostalCodes);

        var clash = await store.UpdateZoneAsync(grove, new(25, ["33133", "33131"]));
        Assert.Equal(CateringFailureCodes.InvalidRequest, clash.ErrorCode);
        Assert.Equal("33131 is already served by the Brickell zone.", clash.Error);

        Assert.True((await store.UpdateZoneAsync(brickell, new(20, null))).IsSuccess);
        Assert.True((await store.UpdateZoneAsync(brickell, new(20, ["33130"]))).IsSuccess);
        Assert.True((await store.UpdateZoneAsync(grove, new(25, ["33133", "33131"]))).IsSuccess);
        var zones = (await store.ListZonesAsync(locationId)).Value!;
        Assert.Equal(["33130"], zones.Single(x => x.Id == brickell).PostalCodes);
        Assert.Equal(["33131", "33133"], zones.Single(x => x.Id == grove).PostalCodes);
    }
}
