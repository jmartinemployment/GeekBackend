using System.Text.RegularExpressions;
using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

public class CateringJobTests
{
    private static string Sql => Regex.Replace(
        File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0104_geek_catering_jobs.sql"))),
        @"--[^\n]*",
        string.Empty);

    [Theory]
    [InlineData(10, 3, 4)]
    [InlineData(10, 1, 10)]
    [InlineData(1, 4, 1)]
    [InlineData(8, 4, 2)]
    public void A_per_person_quantity_is_the_guest_count_divided_by_servings_rounded_up(int guests, int servings, int expected)
    {
        var error = CateringQuantities.WithGuestCount(
            [new CateringPricedLine(CateringPricingModes.PerPerson, servings, 1, 1800)],
            guests,
            out var next);
        Assert.Null(error);
        Assert.Equal(expected, next[0].Quantity);
        Assert.Equal(1800, next[0].UnitPriceCents);
    }

    [Fact]
    public void A_fixed_line_keeps_its_quantity_and_price_when_the_guest_count_changes()
    {
        var lines = new CateringPricedLine[]
        {
            new(CateringPricingModes.PerPerson, 1, 10, 1800),
            new(CateringPricingModes.Fixed, null, 2, 4500),
        };
        var error = CateringQuantities.WithGuestCount(lines, 25, out var next);
        Assert.Null(error);
        Assert.Equal(25, next[0].Quantity);
        Assert.Equal(2, next[1].Quantity);
        Assert.Equal(4500, next[1].UnitPriceCents);
    }

    [Fact]
    public void A_per_person_line_without_servings_is_refused()
    {
        var error = CateringQuantities.WithGuestCount(
            [new CateringPricedLine(CateringPricingModes.PerPerson, null, 1, 1800)],
            10,
            out _);
        Assert.Equal("A per-person line has no servings, so its quantity cannot be computed.", error);
    }

    [Fact]
    public void The_job_checks_list_exactly_the_styles_channels_and_statuses_the_code_knows()
    {
        Assert.Equal(CateringServiceStyles.All, Listed("ck_fulfillments_service_style"));
        Assert.Equal(CateringChannels.All, Listed("ck_fulfillments_channel"));
        Assert.Equal(CateringJobStatuses.All, Listed("ck_fulfillments_status"));
        Assert.Equal(CateringProposalStatuses.All, Listed("ck_proposal_versions_status"));
    }

    [Fact]
    public void Booking_proposal_and_fulfillment_versions_are_xmin_and_not_columns()
    {
        Assert.DoesNotContain("xmin", Sql, StringComparison.OrdinalIgnoreCase);
        using var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options);
        AssertXmin<CateringBookingRow>(db);
        AssertXmin<CateringProposalVersionRow>(db);
        AssertXmin<CateringFulfillmentRow>(db);
    }

    private static void AssertXmin<T>(CateringDbContext db) where T : class
    {
        var version = db.Model.FindEntityType(typeof(T))!.FindProperty("Version");
        Assert.NotNull(version);
        Assert.Equal("xmin", version!.GetColumnName());
        Assert.True(version.IsConcurrencyToken);
    }

    private static string[] Listed(string constraint)
    {
        var match = Regex.Match(Sql, constraint + @"\s+CHECK\s*\(\s*[a-z_]+ IN \(([^)]*)\)");
        Assert.True(match.Success, constraint);
        return Regex.Matches(match.Groups[1].Value, "'([^']+)'").Select(m => m.Groups[1].Value).ToArray();
    }
}
