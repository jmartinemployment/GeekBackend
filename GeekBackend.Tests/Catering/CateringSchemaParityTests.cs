using System.Text.RegularExpressions;
using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// 0103_geek_catering_schema.sql against the EF model, with no database. xmin is not a column in the script.
/// </summary>
public class CateringSchemaParityTests
{
    private static string Sql => Regex.Replace(
        File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0103_geek_catering_schema.sql"))),
        @"--[^\n]*",
        string.Empty);

    private static CateringDbContext NewContext() =>
        new(new DbContextOptionsBuilder<CateringDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options, GeekRepository.Infrastructure.Catering.CateringTenant.For(Guid.NewGuid()));

    [Fact]
    public void The_pricing_mode_check_lists_exactly_the_modes_the_code_knows()
    {
        var match = Regex.Match(Sql, @"ck_catering_items_pricing_mode\s+CHECK\s*\(\s*pricing_mode\s+IN\s*\(([^)]*)\)");
        Assert.True(match.Success);
        var listed = Regex.Matches(match.Groups[1].Value, "'([^']+)'").Select(m => m.Groups[1].Value).OrderBy(v => v, StringComparer.Ordinal);
        Assert.Equal(CateringPricingModes.All.OrderBy(v => v, StringComparer.Ordinal), listed);
    }

    [Fact]
    public void A_per_person_item_requires_servings_and_a_fixed_item_has_none()
    {
        Assert.Contains("pricing_mode = 'per_person' AND servings IS NOT NULL AND servings > 0", Sql, StringComparison.Ordinal);
        Assert.Contains("pricing_mode = 'fixed' AND servings IS NULL", Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void The_item_columns_match_the_script_and_version_is_xmin()
    {
        using var db = NewContext();
        var entity = db.Model.FindEntityType(typeof(GeekRepository.Data.Entities.Catering.CateringItemRow));
        Assert.NotNull(entity);
        Assert.Equal("geek_catering", entity!.GetSchema());
        Assert.Equal("catering_items", entity.GetTableName());

        var version = entity.FindProperty(nameof(GeekRepository.Data.Entities.Catering.CateringItemRow.Version));
        Assert.NotNull(version);
        Assert.Equal("xmin", version!.GetColumnName());
        Assert.True(version.IsConcurrencyToken);

        var columns = entity.GetProperties()
            .Select(p => p.GetColumnName())
            .Where(name => name != "xmin" && name != "business_id") // business_id is added by 0148, see CateringTenancyTests
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        // 0103 creates the table; later scripts add columns (0168: Sprint 2.3 item fields).
        var script = TableColumns("catering_items").Concat(AddedColumns("catering_items")).Distinct().OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(script, columns);
    }

    [Fact]
    public void The_seeded_location_id_is_the_one_the_script_inserts()
    {
        Assert.Contains("a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11", Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Guid.Parse("a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11"), CateringSeed.DevLocationId);
    }

    [Theory]
    [InlineData("", "per_person", 1, 0, null, null, 100, "A name is required.")]
    [InlineData("Lunch", "each", 1, 0, null, null, 100, "pricingMode must be per_person or fixed.")]
    [InlineData("Lunch", "per_person", null, 0, null, null, 100, "A per-person item requires servings of at least 1.")]
    [InlineData("Cake", "fixed", 1, 0, null, null, 100, "A fixed item has no servings.")]
    [InlineData("Cake", "fixed", null, -1, null, null, 100, "Lead time cannot be negative.")]
    [InlineData("Cake", "fixed", null, 0, 4, 1, 100, "Minimum quantity cannot exceed maximum quantity.")]
    public void Validation_refuses_a_menu_row_the_check_constraints_would_refuse(
        string name, string mode, int? servings, int lead, int? min, int? max, int price, string expected) =>
        Assert.Equal(expected, CateringMenuRepository.Validate(name, mode, servings, lead, min, max, price));

    private static IEnumerable<string> AddedColumns(string table)
    {
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql"));
        return Directory.GetFiles(dir, "*.sql")
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), $@"ALTER TABLE geek_catering\.{table} ADD COLUMN IF NOT EXISTS ([a-z_]+)"))
            .Select(m => m.Groups[1].Value);
    }

    private static string[] TableColumns(string table)
    {
        var match = Regex.Match(Sql, $@"CREATE TABLE IF NOT EXISTS geek_catering\.{table}\s*\((.*?)\)\s*;", RegexOptions.Singleline);
        Assert.True(match.Success, table);
        return Regex.Matches(match.Groups[1].Value, @"^\s*([a-z_]+)\s+", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .Where(name => name is not "constraint")
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
    }
}
