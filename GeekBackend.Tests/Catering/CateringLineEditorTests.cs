using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 2.4: typed quantities stay when guests change, and only included lines are in the total.</summary>
public class CateringLineEditorTests
{
    [Fact]
    public void A_typed_per_person_quantity_stays_when_guests_change()
    {
        var error = CateringQuantities.WithGuestCount(
        [
            new CateringPricedLine(CateringPricingModes.PerPerson, 10, 3, 1200, FollowsGuests: true),
            new CateringPricedLine(CateringPricingModes.PerPerson, 10, 7, 1500, FollowsGuests: false),
        ], 45, out var next);
        Assert.Null(error);
        Assert.Equal(5, next[0].Quantity);
        Assert.Equal(7, next[1].Quantity);
    }

    [Fact]
    public void Only_included_lines_are_in_the_total()
    {
        var id = Guid.NewGuid();
        var lines = new[]
        {
            new CateringLine(id, id, "Trays", CateringPricingModes.Fixed, null, 2, 5000),
            new CateringLine(id, id, "Dessert", CateringPricingModes.Fixed, null, 1, 3000, Status: CateringLineStatuses.Optional),
            new CateringLine(id, id, "Staff meal", CateringPricingModes.Fixed, null, 1, 2000, Status: CateringLineStatuses.Internal),
        };
        Assert.Equal(10000, CateringBalances.Subtotal(lines));
    }

    [Theory]
    [InlineData("included", true, true)]
    [InlineData("optional", false, false)]
    [InlineData("internal", false, true)]
    public void Status_decides_total_and_kitchen(string status, bool inTotal, bool made)
    {
        Assert.True(CateringLineStatuses.IsKnown(status));
        Assert.Equal(inTotal, CateringLineStatuses.InTotal(status));
        Assert.Equal(made, CateringLineStatuses.Made(status));
    }

    [Fact]
    public void Migration_adds_the_line_columns_to_both_tables()
    {
        var sql = File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0169_geek_catering_line_editor.sql")));
        Assert.Contains("'fulfillment_lines', 'proposal_lines'", sql);
        foreach (var column in new[] { "follows_guests", "status", "section", "client_note", "kitchen_note" })
            Assert.Contains($"ADD COLUMN IF NOT EXISTS {column}", sql);
    }
}

public class CateringGuestLineTests
{
    [Fact]
    public void A_guest_cannot_set_a_price_status_or_note()
    {
        var location = new CateringLocation(Guid.NewGuid(), "West", null, null, 1, "America/New_York", 30,
            new Dictionary<string, int> { [CateringServiceStyles.Pickup] = 60 });
        var item = Guid.NewGuid();
        var (command, refusal) = CateringGuestOrders.ToEvent(new CateringGuestOrderCommand(
            location.Id, false, null, null, DateTime.UtcNow.AddDays(3), 20,
            [new CateringLineInput(item, 2, UnitPriceCents: 1, Status: "optional", KitchenNote: "free")],
            "Pat", "pat@example.com", null, null), location, []);
        Assert.Null(refusal);
        Assert.Equal(new CateringLineInput(item, 2), Assert.Single(command!.Lines));
    }
}
