using System.Text;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Data;

/// <summary>
/// The geek_catering schema, served to GeekAPI through repo/catering/*.
/// No EF migrations: Migrations/Sql/0103, 0104, 0106, 0107, 0108, 0111, 0112, and 0120 create it, like geek_crm.
/// </summary>
public sealed class CateringDbContext(DbContextOptions<CateringDbContext> options) : DbContext(options)
{
    public const string Schema = "geek_catering";

    public DbSet<CateringLocationRow> Locations => Set<CateringLocationRow>();
    public DbSet<CateringDeliveryZoneRow> DeliveryZones => Set<CateringDeliveryZoneRow>();
    public DbSet<CateringItemRow> Items => Set<CateringItemRow>();
    public DbSet<CateringAccountRow> Accounts => Set<CateringAccountRow>();
    public DbSet<CateringContactRow> Contacts => Set<CateringContactRow>();
    public DbSet<CateringAccountContactRow> AccountContacts => Set<CateringAccountContactRow>();
    public DbSet<CateringBookingRow> Bookings => Set<CateringBookingRow>();
    public DbSet<CateringLeadRow> Leads => Set<CateringLeadRow>();
    public DbSet<CateringProposalVersionRow> ProposalVersions => Set<CateringProposalVersionRow>();
    public DbSet<CateringProposalLineRow> ProposalLines => Set<CateringProposalLineRow>();
    public DbSet<CateringFulfillmentRow> Fulfillments => Set<CateringFulfillmentRow>();
    public DbSet<CateringFulfillmentLineRow> FulfillmentLines => Set<CateringFulfillmentLineRow>();
    public DbSet<CateringFulfillmentRevisionRow> FulfillmentRevisions => Set<CateringFulfillmentRevisionRow>();
    public DbSet<CateringProposalLinkRow> ProposalLinks => Set<CateringProposalLinkRow>();
    public DbSet<CateringPaymentRow> Payments => Set<CateringPaymentRow>();
    public DbSet<CateringDocumentRow> Documents => Set<CateringDocumentRow>();
    public DbSet<CateringStationRow> Stations => Set<CateringStationRow>();
    public DbSet<CateringRecipeRow> Recipes => Set<CateringRecipeRow>();
    public DbSet<CateringPrepItemRow> PrepItems => Set<CateringPrepItemRow>();
    public DbSet<CateringDeliveryProofRow> DeliveryProofs => Set<CateringDeliveryProofRow>();
    public DbSet<CateringAccountGoDocumentRow> AccountGoDocuments => Set<CateringAccountGoDocumentRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CateringLocationRow>(e =>
        {
            e.ToTable("locations", Schema);
            e.HasKey(x => x.Id);
        });
        modelBuilder.Entity<CateringDeliveryZoneRow>(e =>
        {
            e.ToTable("delivery_zones", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.LocationId, x.Name }).IsUnique();
        });
        modelBuilder.Entity<CateringItemRow>(e =>
        {
            e.ToTable("catering_items", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.LocationId);
        });
        modelBuilder.Entity<CateringAccountRow>(e =>
        {
            e.ToTable("accounts", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.LocationId);
        });
        modelBuilder.Entity<CateringAccountGoDocumentRow>(e =>
        {
            e.ToTable("account_go_documents", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.FulfillmentId, x.Kind, x.Revision }).IsUnique();
        });
        modelBuilder.Entity<CateringContactRow>(e =>
        {
            e.ToTable("contacts", Schema);
            e.HasKey(x => x.Id);
        });
        modelBuilder.Entity<CateringAccountContactRow>(e =>
        {
            e.ToTable("account_contacts", Schema);
            e.HasKey(x => new { x.AccountId, x.ContactId });
        });
        modelBuilder.Entity<CateringBookingRow>(e =>
        {
            e.ToTable("bookings", Schema);
            e.HasKey(x => x.Id);
        });
        modelBuilder.Entity<CateringLeadRow>(e =>
        {
            e.ToTable("leads", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.BookingId).IsUnique();
        });
        modelBuilder.Entity<CateringProposalVersionRow>(e =>
        {
            e.ToTable("proposal_versions", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.BookingId, x.VersionNumber }).IsUnique();
        });
        modelBuilder.Entity<CateringProposalLineRow>(e =>
        {
            e.ToTable("proposal_lines", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ProposalVersionId);
        });
        modelBuilder.Entity<CateringFulfillmentRow>(e =>
        {
            e.ToTable("fulfillments", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Status);
        });
        modelBuilder.Entity<CateringFulfillmentLineRow>(e =>
        {
            e.ToTable("fulfillment_lines", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.FulfillmentId);
        });
        modelBuilder.Entity<CateringFulfillmentRevisionRow>(e =>
        {
            e.ToTable("fulfillment_revisions", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.FulfillmentId, x.Revision }).IsUnique();
        });
        modelBuilder.Entity<CateringProposalLinkRow>(e =>
        {
            e.ToTable("proposal_links", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.TokenHash).IsUnique();
        });
        modelBuilder.Entity<CateringPaymentRow>(e =>
        {
            e.ToTable("payments", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.FulfillmentId);
        });
        modelBuilder.Entity<CateringDocumentRow>(e =>
        {
            e.ToTable("documents", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.FulfillmentId);
            e.HasIndex(x => x.ProposalVersionId);
        });
        modelBuilder.Entity<CateringStationRow>(e =>
        {
            e.ToTable("stations", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.LocationId, x.Name }).IsUnique();
        });
        modelBuilder.Entity<CateringRecipeRow>(e =>
        {
            e.ToTable("recipes", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.CateringItemId).IsUnique();
        });
        modelBuilder.Entity<CateringPrepItemRow>(e =>
        {
            e.ToTable("prep_items", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.RecipeId);
            e.Property(x => x.QuantityPerUnit).HasPrecision(12, 3);
        });
        modelBuilder.Entity<CateringDeliveryProofRow>(e =>
        {
            e.ToTable("delivery_proofs", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.FulfillmentId);
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
                property.SetColumnName(ToSnakeCase(property.Name));
        }

        // After snake_case, so Version stays xmin and is not a column the scripts do not have.
        modelBuilder.Entity<CateringLocationRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        modelBuilder.Entity<CateringItemRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        modelBuilder.Entity<CateringBookingRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        modelBuilder.Entity<CateringProposalVersionRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        modelBuilder.Entity<CateringFulfillmentRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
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
