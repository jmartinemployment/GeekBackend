using System.Text;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Data;

/// <summary>
/// The geek_catering schema, served to GeekAPI through repo/catering/*.
/// No EF migrations: Migrations/Sql/0103_geek_catering_schema.sql creates it, like geek_crm.
/// </summary>
public sealed class CateringDbContext(DbContextOptions<CateringDbContext> options) : DbContext(options)
{
    public const string Schema = "geek_catering";

    public DbSet<CateringLocationRow> Locations => Set<CateringLocationRow>();
    public DbSet<CateringItemRow> Items => Set<CateringItemRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CateringLocationRow>(e =>
        {
            e.ToTable("locations", Schema);
            e.HasKey(x => x.Id);
        });
        modelBuilder.Entity<CateringItemRow>(e =>
        {
            e.ToTable("catering_items", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.LocationId);
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
                property.SetColumnName(ToSnakeCase(property.Name));
        }

        // After snake_case, so Version stays the system column and is not a "version" column the script does not have.
        modelBuilder.Entity<CateringItemRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
    }

    private static string ToSnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])))
                    sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
