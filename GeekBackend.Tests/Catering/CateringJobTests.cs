using System.Text.RegularExpressions;
using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

public class CateringJobTests
{
    // 0155 replaces the status check 0104 created (1.3), so the last definition of each constraint wins.
    private static string Sql => Regex.Replace(
        string.Join('\n', new[] { "0104_geek_catering_jobs.sql", "0155_geek_catering_delivered_completed.sql" }.Select(file =>
            File.ReadAllText(Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", file))))),
        @"--[^\n]*",
        string.Empty);

    [Fact]
    public void A_zone_fee_is_refused_for_a_pickup_an_unknown_zone_and_a_short_order()
    {
        Assert.Equal("A pickup has no delivery zone.", CateringZoneRules.Refusal("pickup", true, 5_000, 2_000));
        Assert.Equal("That delivery zone does not exist for this location.", CateringZoneRules.Refusal("drop_off", false, 5_000, 0));
        Assert.Equal("The order is under that zone's minimum.", CateringZoneRules.Refusal("drop_off", true, 1_000, 2_500));
        Assert.Null(CateringZoneRules.Refusal("drop_off", true, 2_500, 2_500));
    }

    [Fact]
    public void Tax_uses_the_location_rate_and_rounds_half_up()
    {
        Assert.Equal(0, CateringBalances.TaxCents(10_000, 0));
        Assert.Equal(1_000, CateringBalances.TaxCents(10_000, 100_000));
        Assert.Equal(888, CateringBalances.TaxCents(10_000, 88_750));
        Assert.Equal("8.875%", CateringBalances.FormatTaxPercent(88_750));
        Assert.Equal("8.8%", CateringBalances.FormatTaxPercent(88_000));
        Assert.Null(CateringMenuRepository.ValidateLocation(null, null));
        Assert.Null(CateringMenuRepository.ValidateLocation(88_750, 120));
        Assert.NotNull(CateringMenuRepository.ValidateLocation(1_000_001, null));
        Assert.NotNull(CateringMenuRepository.ValidateLocation(null, 0));
    }

    [Fact]
    public void Location_settings_sql_stores_a_rate_a_cap_and_zones_without_an_xmin_column()
    {
        var sql = Regex.Replace(
            File.ReadAllText(Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0111_geek_catering_location_settings.sql"))),
            @"--[^\n]*",
            string.Empty);
        Assert.Contains("tax_rate_ppm", sql, StringComparison.Ordinal);
        Assert.Contains("daily_guest_cap", sql, StringComparison.Ordinal);
        Assert.Contains("delivery_zones", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("xmin", sql, StringComparison.OrdinalIgnoreCase);
    }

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

    [Theory]
    [InlineData(true, "draft", "This link has been revoked.")]
    [InlineData(false, "superseded", "This link is for an older version.")]
    [InlineData(false, "confirmed", "This link can no longer be accepted.")]
    [InlineData(false, "cancelled", "This link can no longer be accepted.")]
    public void A_link_is_refused_when_it_is_revoked_or_the_version_was_not_sent(bool revoked, string status, string expected)
    {
        Assert.Equal(expected, CateringProposalLinks.Refusal(revoked, status));
    }

    [Fact]
    public void A_draft_link_can_be_accepted_and_the_token_is_256_bits()
    {
        Assert.Null(CateringProposalLinks.Refusal(false, CateringProposalStatuses.Draft));
        var token = CateringProposalLinks.NewToken();
        Assert.Equal(43, token.Length);
        Assert.Equal(32, CateringProposalLinks.Hash(token).Length);
        Assert.DoesNotContain('+', token);
        Assert.DoesNotContain('/', token);
    }

    [Fact]
    public void Proposal_links_store_a_hash_and_not_a_row_version_column()
    {
        var sql = Regex.Replace(
            File.ReadAllText(Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0106_geek_catering_proposal_links.sql"))),
            @"--[^\n]*",
            string.Empty);
        Assert.Contains("proposal_links", sql, StringComparison.Ordinal);
        Assert.Contains("token_hash", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("xmin", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_deposit_reduces_the_balance_and_a_void_does_not()
    {
        var lines = new[] { new CateringLine(Guid.NewGuid(), Guid.NewGuid(), "Box lunch", "per_person", 1, 10, 1800) };
        var deposit = new CateringPayment(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2500, "deposit", null, null, DateTime.UtcNow);
        var voided = deposit with { VoidedAt = DateTime.UtcNow, VoidReason = "Recorded on the wrong job." };
        Assert.Equal(18000, CateringBalances.Subtotal(lines));
        Assert.Equal(2500, CateringBalances.Applied([deposit]));
        Assert.Equal(15500, CateringBalances.Due(18000, CateringBalances.Applied([deposit])));
        Assert.Equal(0, CateringBalances.Applied([voided]));
    }

    [Fact]
    public void An_expired_certificate_does_not_apply()
    {
        var today = new DateOnly(2026, 12, 3);
        Assert.True(CateringBalances.CertificateApplies(true, null, today));
        Assert.True(CateringBalances.CertificateApplies(true, new DateOnly(2026, 12, 3), today));
        Assert.False(CateringBalances.CertificateApplies(true, new DateOnly(2026, 12, 2), today));
        Assert.False(CateringBalances.CertificateApplies(false, null, today));
    }

    [Fact]
    public void A_later_revision_is_a_different_pdf_and_the_file_is_a_pdf()
    {
        var first = Page(1);
        var second = Page(2);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(first[..5]));
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void A_line_without_a_recipe_stays_on_the_board_as_unassigned()
    {
        var line = new CateringLine(Guid.NewGuid(), Guid.NewGuid(), "Cake", "fixed", null, 2, 4500);
        var task = Assert.Single(CateringProduction.Expand([line], []));
        Assert.Equal(CateringProduction.UnassignedStation, task.StationName);
        Assert.Equal(2m, task.Quantity);
        Assert.False(task.HasRecipe);
    }

    [Fact]
    public void Prep_quantity_is_the_recipe_amount_times_the_line_quantity()
    {
        var itemId = Guid.NewGuid();
        var line = new CateringLine(Guid.NewGuid(), itemId, "Box lunch", "per_person", 1, 10, 1800);
        var recipe = new CateringRecipe(Guid.NewGuid(), Guid.NewGuid(), itemId, "Box lunch",
        [
            new CateringPrepItem(Guid.NewGuid(), Guid.NewGuid(), "Cold", 1, "Sandwich", 1.5m, "each", 0),
        ]);
        var task = Assert.Single(CateringProduction.Expand([line], [recipe]));
        Assert.Equal("Cold", task.StationName);
        Assert.Equal(15m, task.Quantity);
        Assert.True(task.HasRecipe);
    }

    [Theory]
    [InlineData("confirmed", "in_production", null)]
    [InlineData("in_production", "out_for_delivery", null)]
    [InlineData("confirmed", "out_for_delivery", "A job in confirmed cannot move to out_for_delivery.")]
    [InlineData("draft", "in_production", "A job in draft cannot move to in_production.")]
    [InlineData("draft", "confirmed", null)]
    [InlineData("delivered", "completed", null)]
    [InlineData("out_for_delivery", "delivered", "A job in out_for_delivery cannot move to delivered.")]
    [InlineData("in_production", "delivered", "A delivery is marked delivered by recording its proof.")]
    [InlineData("cancelled", "in_production", "A job in cancelled cannot move to in_production.")]
    public void Production_moves_only_one_step(string from, string to, string? expected)
    {
        Assert.Equal(expected, CateringProduction.Move(from, to));
    }

    [Fact]
    public void Proof_is_refused_for_a_pickup_and_until_the_job_is_out_for_delivery()
    {
        Assert.Equal("A pickup has no delivery to prove.", CateringProduction.ProofRefusal("out_for_delivery", "pickup"));
        Assert.Equal("Proof of delivery is recorded when the job is out for delivery.", CateringProduction.ProofRefusal("in_production", "drop_off"));
        Assert.Null(CateringProduction.ProofRefusal("out_for_delivery", "drop_off"));
        Assert.False(CateringProduction.OnDriverRoute("pickup"));
        Assert.True(CateringProduction.OnDriverRoute("drop_off"));
    }

    [Fact]
    public void A_label_is_a_pdf_and_a_different_revision_is_a_different_file()
    {
        var tasks = new[] { new CateringKitchenTask("Cold", 1, "Sandwich", 10m, "each", true) };
        var first = GeekAPI.Services.Catering.CateringPdf.RenderLabels(1, "Hall", DateTime.UnixEpoch, [], tasks);
        var second = GeekAPI.Services.Catering.CateringPdf.RenderLabels(2, "Hall", DateTime.UnixEpoch, [], tasks);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(first[..5]));
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void The_production_script_stores_the_graph_and_a_voidable_proof()
    {
        var sql = Regex.Replace(
            File.ReadAllText(Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0108_geek_catering_production.sql"))),
            @"--[^\n]*",
            string.Empty);
        Assert.Contains("stations", sql, StringComparison.Ordinal);
        Assert.Contains("recipes", sql, StringComparison.Ordinal);
        Assert.Contains("prep_items", sql, StringComparison.Ordinal);
        Assert.Contains("delivery_proofs", sql, StringComparison.Ordinal);
        Assert.Contains("'label'", sql, StringComparison.Ordinal);
        Assert.Contains("voided_at", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("xmin", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Documents_and_payments_are_stored_and_a_row_version_is_not_a_column()
    {
        var sql = Regex.Replace(
            File.ReadAllText(Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0107_geek_catering_documents.sql"))),
            @"--[^\n]*",
            string.Empty);
        Assert.Contains("payments", sql, StringComparison.Ordinal);
        Assert.Contains("documents", sql, StringComparison.Ordinal);
        Assert.Contains("tax_certificate", sql, StringComparison.Ordinal);
        Assert.Contains("voided_at", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("xmin", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] Page(int revision) =>
        GeekAPI.Services.Catering.CateringPdf.Render(new GeekAPI.Services.Catering.CateringPdfDocument(
            "invoice",
            revision,
            "Invoice",
            10,
            "drop_off",
            "Hall",
            [],
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            [],
            18000,
            revision == 1 ? 0 : 2500,
            revision == 1 ? 18000 : 15500,
            "No tax rate is set for this location."));

    [Fact]
    public void Booking_proposal_and_fulfillment_versions_are_xmin_and_not_columns()
    {
        Assert.DoesNotContain("xmin", Sql, StringComparison.OrdinalIgnoreCase);
        using var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options, GeekRepository.Infrastructure.Catering.CateringTenant.For(Guid.NewGuid()));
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
        var match = Regex.Matches(Sql, constraint + @"\s+CHECK\s*\(\s*[a-z_]+ IN \(([^)]*)\)").LastOrDefault();
        Assert.True(match is { Success: true }, constraint);
        return Regex.Matches(match!.Groups[1].Value, "'([^']+)'").Select(m => m.Groups[1].Value).ToArray();
    }
}
