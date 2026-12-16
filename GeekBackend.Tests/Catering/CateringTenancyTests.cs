using System.Text.RegularExpressions;
using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>P1.1: the EF half of tenant isolation. The Postgres half is in GeekBackend.IntegrationTests/CateringTenancyIntegrationTests.</summary>
public class CateringTenancyTests
{
    private static string Script => Sql("0148_geek_catering_tenancy.sql");

    /// <summary>Tenant tables added after 0148, each with the migration that forces its row-level security.</summary>
    private static readonly Dictionary<string, string> LaterTables = new(StringComparer.Ordinal)
    {
        ["files"] = "0151_geek_catering_files.sql",
        ["zone_postal_codes"] = "0156_geek_catering_zone_postal_codes.sql",
        ["books_customers"] = "0163_geek_catering_books_events.sql",
        ["books_contacts"] = "0163_geek_catering_books_events.sql",
        ["customer_settings"] = "0164_geek_catering_customers_from_books.sql",
        ["notifications"] = "0166_geek_catering_notifications.sql",
        ["notification_reads"] = "0166_geek_catering_notifications.sql",
        ["books_taxes"] = "0175_geek_catering_taxes_from_books.sql",
        ["tax_categories"] = "0175_geek_catering_taxes_from_books.sql",
        ["booking_installments"] = "0176_geek_catering_payment_schedule.sql",
        ["booking_invoices"] = "0179_geek_catering_booking_invoices.sql",
        ["pos_event_receipts"] = "0180_geek_catering_geek_pos.sql",
        ["pos_disputes"] = "0180_geek_catering_geek_pos.sql",
        ["email_messages"] = "0182_geek_catering_email.sql",
        ["house_account_codes"] = "0185_geek_catering_storefront_checkout.sql",
        ["special_menus"] = "0186_geek_catering_special_menus.sql",
        ["proposal_offers"] = "0188_geek_catering_proposal_page.sql",
        ["proposal_acceptances"] = "0188_geek_catering_proposal_page.sql",
        ["proposal_change_requests"] = "0188_geek_catering_proposal_page.sql",
        ["lead_activities"] = "0189_geek_catering_quote_pipeline.sql",
        ["people"] = "0189_geek_catering_quote_pipeline.sql",
        ["tasks"] = "0189_geek_catering_quote_pipeline.sql",
        ["rooms"] = "0190_geek_catering_calendar_rooms_papers.sql",
        ["paper_prints"] = "0191_geek_catering_kitchen_delivery.sql",
        ["prep_checks"] = "0191_geek_catering_kitchen_delivery.sql",
        ["standing_orders"] = "0192_geek_catering_repeat_business.sql",
        ["client_logins"] = "0193_geek_catering_clients.sql",
        ["client_invites"] = "0193_geek_catering_clients.sql",
        ["haccp_temp_logs"] = "0195_geek_catering_haccp_reminders.sql",
        ["reminder_rules"] = "0195_geek_catering_haccp_reminders.sql",
        ["portal_settings"] = "0196_geek_catering_portal_pages.sql",
        ["portal_pages"] = "0196_geek_catering_portal_pages.sql",
        ["portal_suppliers"] = "0197_geek_catering_food_suppliers.sql",
        ["supplier_products"] = "0197_geek_catering_food_suppliers.sql",
        ["ingredients"] = "0197_geek_catering_food_suppliers.sql",
        ["recipe_ingredients"] = "0197_geek_catering_food_suppliers.sql",
        ["purchase_orders"] = "0197_geek_catering_food_suppliers.sql",
        ["purchase_order_lines"] = "0197_geek_catering_food_suppliers.sql",
        ["receiving_logs"] = "0197_geek_catering_food_suppliers.sql",
    };

    private static string Sql(string file) => Regex.Replace(
        File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", file))),
        @"--[^\n]*", string.Empty);

    private static DbContextOptions<CateringDbContext> Options(string name) =>
        new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(name).Options;

    [Fact]
    public async Task A_business_never_reads_another_businesss_rows_even_by_id()
    {
        var name = Guid.NewGuid().ToString();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Guid locationOfB;
        await using (var seedA = new CateringDbContext(Options(name), CateringTenant.For(a)))
        {
            seedA.Locations.Add(new CateringLocationRow { Id = Guid.NewGuid(), Name = "A kitchen" });
            await seedA.SaveChangesAsync();
        }
        await using (var seedB = new CateringDbContext(Options(name), CateringTenant.For(b)))
        {
            var row = new CateringLocationRow { Id = Guid.NewGuid(), Name = "B kitchen" };
            locationOfB = row.Id;
            seedB.Locations.Add(row);
            await seedB.SaveChangesAsync();
        }

        await using var asA = new CateringDbContext(Options(name), CateringTenant.For(a));
        Assert.Equal(["A kitchen"], await asA.Locations.Select(x => x.Name).ToListAsync());
        Assert.Null(await asA.Locations.FirstOrDefaultAsync(x => x.Id == locationOfB));
        Assert.False(await asA.Locations.AnyAsync(x => x.Id == locationOfB));
    }

    [Fact]
    public async Task With_no_active_business_nothing_is_readable_and_nothing_can_be_saved()
    {
        var name = Guid.NewGuid().ToString();
        await using (var seed = new CateringDbContext(Options(name), CateringTenant.For(Guid.NewGuid())))
        {
            seed.Locations.Add(new CateringLocationRow { Id = Guid.NewGuid(), Name = "Kitchen" });
            await seed.SaveChangesAsync();
        }

        await using var none = new CateringDbContext(Options(name), new CateringTenant());
        Assert.Empty(await none.Locations.ToListAsync());
        none.Locations.Add(new CateringLocationRow { Id = Guid.NewGuid(), Name = "Orphan" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => none.SaveChangesAsync());
    }

    [Fact]
    public async Task A_new_row_takes_the_active_business_and_cannot_name_another()
    {
        var active = Guid.NewGuid();
        await using var db = new CateringDbContext(Options(Guid.NewGuid().ToString()), CateringTenant.For(active));
        var row = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Kitchen" };
        db.Locations.Add(row);
        await db.SaveChangesAsync();
        Assert.Equal(active, row.BusinessId);

        db.Locations.Add(new CateringLocationRow { Id = Guid.NewGuid(), Name = "Smuggled", BusinessId = Guid.NewGuid() });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public void Every_tenant_row_maps_business_id_and_the_script_covers_its_table()
    {
        using var db = new CateringDbContext(Options(Guid.NewGuid().ToString()), new CateringTenant());
        var tenantTypes = db.Model.GetEntityTypes().Where(t => typeof(ICateringTenantRow).IsAssignableFrom(t.ClrType)).ToList();
        Assert.Equal(21 + LaterTables.Count, tenantTypes.Count);

        var listed = Regex.Match(Script, @"ARRAY\[(.*?)\]", RegexOptions.Singleline).Groups[1].Value;
        var scriptTables = Regex.Matches(listed, "'([a-z_]+)'").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

        foreach (var type in tenantTypes)
        {
            Assert.Equal("business_id", type.FindProperty(nameof(ICateringTenantRow.BusinessId))!.GetColumnName());
            var table = type.GetTableName()!;
            if (LaterTables.TryGetValue(table, out var later))
            {
                var sql = Sql(later);
                // Either spelled out for the table, or the table is in the script's loop over format('... geek_catering.%I ...').
                var looped = sql.Contains($"'{table}'", StringComparison.Ordinal)
                    && sql.Contains("ALTER TABLE geek_catering.%I FORCE ROW LEVEL SECURITY", StringComparison.Ordinal)
                    && sql.Contains("CREATE POLICY tenant_isolation ON geek_catering.%I", StringComparison.Ordinal);
                Assert.True(looped || sql.Contains($"ALTER TABLE geek_catering.{table} FORCE ROW LEVEL SECURITY", StringComparison.Ordinal), table);
                Assert.True(looped || sql.Contains($"CREATE POLICY tenant_isolation ON geek_catering.{table}", StringComparison.Ordinal), table);
            }
            else
            {
                Assert.Contains(table, scriptTables);
            }
            Assert.NotNull(type.GetQueryFilter());
        }
        Assert.Equal(tenantTypes.Count - LaterTables.Count, scriptTables.Count);
    }

    [Fact]
    public void The_script_forces_row_level_security_for_a_role_that_cannot_bypass_it()
    {
        Assert.Contains("NOSUPERUSER NOBYPASSRLS", Script, StringComparison.Ordinal);
        Assert.Contains("FORCE ROW LEVEL SECURITY", Script, StringComparison.Ordinal);
        Assert.Contains("WITH CHECK", Script, StringComparison.Ordinal);
        Assert.Contains("current_setting(''app.business_id'', true)", Script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("demo", true)]
    [InlineData("la-cucina-2", true)]
    [InlineData("a", false)]
    [InlineData("-bad", false)]
    [InlineData("bad-", false)]
    [InlineData("Upper", false)]
    [InlineData("has space", false)]
    [InlineData("", false)]
    public void A_slug_is_a_valid_host_label(string slug, bool valid) =>
        Assert.Equal(valid, CateringBusinessRules.IsValidSlug(slug));

    [Theory]
    [InlineData("www")]
    [InlineData("api")]
    [InlineData("pos")]
    [InlineData("demo")]
    [InlineData("staging")]
    [InlineData("oauth")]
    [InlineData("webmail")]
    [InlineData("legal")]
    [InlineData("geek-cater")]
    [InlineData("geek-accounting")]
    [InlineData("geekoauth")]
    [InlineData("orderstack")]
    public void The_platform_keeps_its_own_host_labels(string slug) =>
        Assert.Contains(slug, CateringBusinessRules.ReservedSlugs);

    [Fact]
    public void Every_reserved_label_is_itself_a_valid_slug_and_the_list_has_all_49() =>
        Assert.Equal(49, CateringBusinessRules.ReservedSlugs.Count(CateringBusinessRules.IsValidSlug));
}
