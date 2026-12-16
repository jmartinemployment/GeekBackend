using System.Linq.Expressions;
using System.Text;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Data;

/// <summary>
/// The geek_catering schema, served to GeekAPI through repo/catering/*.
/// No EF migrations: Migrations/Sql/0103, 0104, 0106, 0107, 0108, 0111, 0112, 0120, 0148 (tenancy), and 0149 (hosts) create it, like geek_crm.
/// </summary>
public sealed class CateringDbContext(DbContextOptions<CateringDbContext> options, ICateringTenant tenant) : DbContext(options)
{
    public const string Schema = "geek_catering";

    /// <summary>The active business. Guid.Empty when none, which matches no row. Read by the query filters on every query.</summary>
    public Guid CurrentBusinessId => tenant.BusinessId ?? Guid.Empty;

    public DbSet<CateringBusinessRow> Businesses => Set<CateringBusinessRow>();
    public DbSet<CateringBusinessHostRow> BusinessHosts => Set<CateringBusinessHostRow>();
    public DbSet<CateringTokenBusinessIndexRow> TokenBusinessIndex => Set<CateringTokenBusinessIndexRow>();
    public DbSet<CateringSaasProvisionRequestRow> SaasProvisionRequests => Set<CateringSaasProvisionRequestRow>();
    public DbSet<CateringFileRow> Files => Set<CateringFileRow>();
    public DbSet<CateringLocationRow> Locations => Set<CateringLocationRow>();
    public DbSet<CateringDeliveryZoneRow> DeliveryZones => Set<CateringDeliveryZoneRow>();
    public DbSet<CateringZonePostalCodeRow> ZonePostalCodes => Set<CateringZonePostalCodeRow>();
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
    public DbSet<CateringCustomerSettingsRow> CustomerSettings => Set<CateringCustomerSettingsRow>();
    public DbSet<CateringHouseCodeRow> HouseCodes => Set<CateringHouseCodeRow>();
    public DbSet<CateringSpecialMenuRow> SpecialMenus => Set<CateringSpecialMenuRow>();
    public DbSet<CateringProposalOfferRow> ProposalOffers => Set<CateringProposalOfferRow>();
    public DbSet<CateringProposalAcceptanceRow> ProposalAcceptances => Set<CateringProposalAcceptanceRow>();
    public DbSet<CateringProposalChangeRequestRow> ProposalChangeRequests => Set<CateringProposalChangeRequestRow>();
    public DbSet<CateringLeadActivityRow> LeadActivities => Set<CateringLeadActivityRow>();
    public DbSet<CateringPersonRow> People => Set<CateringPersonRow>();
    public DbSet<CateringTaskRow> Tasks => Set<CateringTaskRow>();
    public DbSet<CateringRoomRow> Rooms => Set<CateringRoomRow>();
    public DbSet<CateringPaperPrintRow> PaperPrints => Set<CateringPaperPrintRow>();
    public DbSet<CateringPrepCheckRow> PrepChecks => Set<CateringPrepCheckRow>();
    public DbSet<CateringStandingOrderRow> StandingOrders => Set<CateringStandingOrderRow>();
    public DbSet<CateringClientLoginRow> ClientLogins => Set<CateringClientLoginRow>();
    public DbSet<CateringClientInviteRow> ClientInvites => Set<CateringClientInviteRow>();
    public DbSet<CateringBooksCustomerRow> BooksCustomers => Set<CateringBooksCustomerRow>();
    public DbSet<CateringBooksTaxRow> BooksTaxes => Set<CateringBooksTaxRow>();
    public DbSet<CateringTaxCategoryRow> TaxCategories => Set<CateringTaxCategoryRow>();
    public DbSet<CateringInstallmentRow> Installments => Set<CateringInstallmentRow>();
    public DbSet<CateringBookingInvoiceRow> BookingInvoices => Set<CateringBookingInvoiceRow>();
    public DbSet<CateringPosEventReceiptRow> PosEventReceipts => Set<CateringPosEventReceiptRow>();
    public DbSet<CateringPosDisputeRow> PosDisputes => Set<CateringPosDisputeRow>();
    public DbSet<CateringEmailMessageRow> EmailMessages => Set<CateringEmailMessageRow>();

    /// <summary>The business this request acts for (Sprint 4.2: its default tax and tax mapping).</summary>
    public Guid? ActiveBusinessId => tenant.BusinessId;
    public DbSet<CateringBooksContactRow> BooksContacts => Set<CateringBooksContactRow>();
    public DbSet<CateringNotificationRow> Notifications => Set<CateringNotificationRow>();
    public DbSet<CateringNotificationReadRow> NotificationReads => Set<CateringNotificationReadRow>();
    public DbSet<CateringHaccpTempLogRow> HaccpTempLogs => Set<CateringHaccpTempLogRow>();
    public DbSet<CateringReminderRuleRow> ReminderRules => Set<CateringReminderRuleRow>();
    public DbSet<CateringPortalSettingsRow> PortalSettings => Set<CateringPortalSettingsRow>();
    public DbSet<CateringPortalPageRow> PortalPages => Set<CateringPortalPageRow>();
    public DbSet<CateringSupplierTemplateRow> SupplierTemplates => Set<CateringSupplierTemplateRow>();
    public DbSet<CateringPortalSupplierRow> PortalSuppliers => Set<CateringPortalSupplierRow>();
    public DbSet<CateringSupplierProductRow> SupplierProducts => Set<CateringSupplierProductRow>();
    public DbSet<CateringIngredientRow> Ingredients => Set<CateringIngredientRow>();
    public DbSet<CateringRecipeIngredientRow> RecipeIngredients => Set<CateringRecipeIngredientRow>();
    public DbSet<CateringPurchaseOrderRow> PurchaseOrders => Set<CateringPurchaseOrderRow>();
    public DbSet<CateringPurchaseOrderLineRow> PurchaseOrderLines => Set<CateringPurchaseOrderLineRow>();
    public DbSet<CateringReceivingLogRow> ReceivingLogs => Set<CateringReceivingLogRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CateringBusinessRow>(e =>
        {
            e.ToTable("businesses", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Slug).IsUnique();
            e.Property(x => x.Brand).HasColumnType("jsonb");
            e.Property(x => x.LostReasons).HasColumnType("jsonb");
            e.Property(x => x.LeadSources).HasColumnType("jsonb");
            e.Property(x => x.PackDefaults).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringBusinessHostRow>(e =>
        {
            e.ToTable("business_hosts", Schema);
            e.HasKey(x => x.Host);
            e.HasIndex(x => x.BusinessId);
            e.Property(x => x.VerificationJson).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringTokenBusinessIndexRow>(e =>
        {
            e.ToTable("token_business_index", Schema);
            e.HasKey(x => x.TokenHash);
            e.HasIndex(x => x.BusinessId);
        });
        modelBuilder.Entity<CateringSaasProvisionRequestRow>(e =>
        {
            e.ToTable("saas_provision_requests", Schema);
            e.HasKey(x => x.IdempotencyKey);
        });
        modelBuilder.Entity<CateringHaccpTempLogRow>(e =>
        {
            e.ToTable("haccp_temp_logs", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.BusinessId, x.FulfillmentId, x.RecordedAt });
        });
        modelBuilder.Entity<CateringReminderRuleRow>(e =>
        {
            e.ToTable("reminder_rules", Schema);
            e.HasKey(x => x.BusinessId);
        });
        modelBuilder.Entity<CateringPortalSettingsRow>(e =>
        {
            e.ToTable("portal_settings", Schema);
            e.HasKey(x => x.BusinessId);
            e.Property(x => x.HeaderLinks).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringPortalPageRow>(e =>
        {
            e.ToTable("portal_pages", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.BusinessId, x.Slug }).IsUnique();
            e.Property(x => x.Modules).HasColumnType("jsonb");
            e.Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        });
        modelBuilder.Entity<CateringSupplierTemplateRow>(e =>
        {
            e.ToTable("supplier_templates", Schema);
            e.HasKey(x => x.Slug);
            e.Property(x => x.RequiredFields).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringPortalSupplierRow>(e =>
        {
            e.ToTable("portal_suppliers", Schema);
            e.HasKey(x => x.Id);
            e.Property(x => x.DeliveryDays).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringSupplierProductRow>(e =>
        {
            e.ToTable("supplier_products", Schema);
            e.HasKey(x => x.Id);
            e.Property(x => x.Allergens).HasColumnType("jsonb");
            e.Property(x => x.MayContainAllergens).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringIngredientRow>(e =>
        {
            e.ToTable("ingredients", Schema);
            e.HasKey(x => x.Id);
            e.Property(x => x.Allergens).HasColumnType("jsonb");
            e.Property(x => x.MayContainAllergens).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringRecipeIngredientRow>(e =>
        {
            e.ToTable("recipe_ingredients", Schema);
            e.HasKey(x => x.Id);
        });
        modelBuilder.Entity<CateringPurchaseOrderRow>(e =>
        {
            e.ToTable("purchase_orders", Schema);
            e.HasKey(x => x.Id);
        });
        modelBuilder.Entity<CateringPurchaseOrderLineRow>(e =>
        {
            e.ToTable("purchase_order_lines", Schema);
            e.HasKey(x => x.Id);
        });
        modelBuilder.Entity<CateringReceivingLogRow>(e =>
        {
            e.ToTable("receiving_logs", Schema);
            e.HasKey(x => x.Id);
        });
        modelBuilder.Entity<CateringFileRow>(e =>
        {
            e.ToTable("files", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Key).IsUnique();
            e.HasIndex(x => x.BusinessId);
        });
        modelBuilder.Entity<CateringSpecialMenuRow>(e =>
        {
            e.ToTable("special_menus", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
            e.Property(x => x.ItemIds).HasColumnType("jsonb");
            e.Property(x => x.Overrides).HasColumnType("jsonb");
            e.Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        });
        modelBuilder.Entity<CateringProposalOfferRow>(e =>
        {
            e.ToTable("proposal_offers", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
            e.Property(x => x.VersionIds).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringProposalAcceptanceRow>(e =>
        {
            e.ToTable("proposal_acceptances", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
            e.HasIndex(x => x.BookingId).IsUnique();
            e.Property(x => x.Signature).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringProposalChangeRequestRow>(e =>
        {
            e.ToTable("proposal_change_requests", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
        });
        // The quote pipeline and tasks (0189, Sprint 7).
        modelBuilder.Entity<CateringLeadActivityRow>(e =>
        {
            e.ToTable("lead_activities", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
        });
        modelBuilder.Entity<CateringPersonRow>(e =>
        {
            e.ToTable("people", Schema);
            e.HasKey(x => new { x.BusinessId, x.UserId });
        });
        modelBuilder.Entity<CateringTaskRow>(e =>
        {
            e.ToTable("tasks", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
        });
        modelBuilder.Entity<CateringRoomRow>(e =>
        {
            e.ToTable("rooms", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
        });
        modelBuilder.Entity<CateringPaperPrintRow>(e =>
        {
            e.ToTable("paper_prints", Schema);
            e.HasKey(x => new { x.BusinessId, x.FulfillmentId, x.Kind });
        });
        modelBuilder.Entity<CateringClientLoginRow>(e =>
        {
            e.ToTable("client_logins", Schema);
            e.HasKey(x => new { x.BusinessId, x.UserId });
        });
        modelBuilder.Entity<CateringClientInviteRow>(e =>
        {
            e.ToTable("client_invites", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
            e.HasIndex(x => x.TokenHash).IsUnique();
        });
        modelBuilder.Entity<CateringStandingOrderRow>(e =>
        {
            e.ToTable("standing_orders", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
            e.Property(x => x.Weekdays).HasColumnType("jsonb");
            e.Property(x => x.Template).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringPrepCheckRow>(e =>
        {
            e.ToTable("prep_checks", Schema);
            e.HasKey(x => new { x.BusinessId, x.FulfillmentId, x.TaskKey });
            e.Property(x => x.Quantity).HasPrecision(14, 3);
        });
        modelBuilder.Entity<CateringHouseCodeRow>(e =>
        {
            e.ToTable("house_account_codes", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
        });
        modelBuilder.Entity<CateringLocationRow>(e =>
        {
            e.ToTable("locations", Schema);
            e.HasKey(x => x.Id);
            e.Property(x => x.ServeMinutes).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CateringDeliveryZoneRow>(e =>
        {
            e.ToTable("delivery_zones", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.LocationId, x.Name }).IsUnique();
        });
        modelBuilder.Entity<CateringZonePostalCodeRow>(e =>
        {
            e.ToTable("zone_postal_codes", Schema);
            e.HasKey(x => new { x.ZoneId, x.PostalCode });
            e.HasIndex(x => new { x.LocationId, x.PostalCode }).IsUnique();
            e.HasOne<CateringDeliveryZoneRow>().WithMany().HasForeignKey(x => x.ZoneId).OnDelete(DeleteBehavior.Cascade);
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
        modelBuilder.Entity<CateringCustomerSettingsRow>(e =>
        {
            e.ToTable("customer_settings", Schema);
            e.HasKey(x => new { x.BusinessId, x.AccountGoCustomerId });
        });
        modelBuilder.Entity<CateringBooksCustomerRow>(e =>
        {
            e.ToTable("books_customers", Schema);
            e.HasKey(x => new { x.BusinessId, x.CustomerId });
        });
        modelBuilder.Entity<CateringNotificationRow>(e =>
        {
            e.ToTable("notifications", Schema);
            e.HasKey(x => new { x.BusinessId, x.Id });
        });
        modelBuilder.Entity<CateringNotificationReadRow>(e =>
        {
            e.ToTable("notification_reads", Schema);
            e.HasKey(x => new { x.BusinessId, x.NotificationId, x.Person });
            e.HasOne<CateringNotificationRow>().WithMany().HasForeignKey(x => new { x.BusinessId, x.NotificationId }).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<CateringBooksContactRow>(e =>
        {
            e.ToTable("books_contacts", Schema);
            e.HasKey(x => new { x.BusinessId, x.ContactId, x.CustomerId });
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
            // The foreign keys the scripts create, declared so EF inserts a parent row before the rows that refer to it in one save.
            e.HasOne<CateringAccountRow>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CateringContactRow>().WithMany().HasForeignKey(x => x.ContactId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<CateringBookingRow>(e =>
        {
            e.ToTable("bookings", Schema);
            e.HasKey(x => x.Id);
            e.HasOne<CateringAccountRow>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CateringContactRow>().WithMany().HasForeignKey(x => x.ContactId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<CateringLeadRow>(e =>
        {
            e.ToTable("leads", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.BookingId).IsUnique();
            e.HasOne<CateringBookingRow>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<CateringProposalVersionRow>(e =>
        {
            e.ToTable("proposal_versions", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.BookingId, x.VersionNumber }).IsUnique();
            e.HasOne<CateringBookingRow>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);
        });
        // Dietary needs (0170, Sprint 2.5).
        modelBuilder.Entity<CateringProposalVersionRow>().Property(x => x.DietaryNeeds).HasColumnType("jsonb");
        modelBuilder.Entity<CateringFulfillmentRow>().Property(x => x.DietaryNeeds).HasColumnType("jsonb");
        modelBuilder.Entity<CateringBusinessRow>().Property(x => x.DefaultCharges).HasColumnType("jsonb");
        // The invoice lifecycle (0179, Sprint 4.7).
        modelBuilder.Entity<CateringBookingInvoiceRow>(e =>
        {
            e.ToTable("booking_invoices", "geek_catering");
            e.HasKey(x => new { x.BusinessId, x.Id });
            e.Property(x => x.Groups).HasColumnType("jsonb");
        });
        // Transactional email (0182, Track P4).
        modelBuilder.Entity<CateringEmailMessageRow>(e =>
        {
            e.ToTable("email_messages", "geek_catering");
            e.HasKey(x => new { x.BusinessId, x.Id });
        });
        // Geek-POS (0180, Track P3).
        modelBuilder.Entity<CateringPosEventReceiptRow>(e =>
        {
            e.ToTable("pos_event_receipts", "geek_catering");
            e.HasKey(x => new { x.BusinessId, x.EventId });
        });
        modelBuilder.Entity<CateringPosDisputeRow>(e =>
        {
            e.ToTable("pos_disputes", "geek_catering");
            e.HasKey(x => new { x.BusinessId, x.Id });
        });
        // The payment schedule (0176, Sprint 4.3).
        modelBuilder.Entity<CateringInstallmentRow>(e =>
        {
            e.ToTable("booking_installments", "geek_catering");
            e.HasKey(x => new { x.BusinessId, x.Id });
        });
        modelBuilder.Entity<CateringLocationRow>().Property(x => x.DepositRules).HasColumnType("jsonb");
        modelBuilder.Entity<CateringLocationRow>().Property(x => x.Ordering).HasColumnType("jsonb");
        // Taxes from Geek-Accounting (0175, Sprint 4.2).
        modelBuilder.Entity<CateringBooksTaxRow>(e =>
        {
            e.ToTable("books_taxes", "geek_catering");
            e.HasKey(x => new { x.BusinessId, x.TaxId });
            e.Property(x => x.Rate).HasColumnType("numeric(9,4)");
        });
        modelBuilder.Entity<CateringTaxCategoryRow>(e =>
        {
            e.ToTable("tax_categories", "geek_catering");
            e.HasKey(x => new { x.BusinessId, x.Category });
        });
        modelBuilder.Entity<CateringFulfillmentLineRow>().Property(x => x.TaxRate).HasColumnType("numeric(9,4)");
        modelBuilder.Entity<CateringProposalLineRow>().Property(x => x.TaxRate).HasColumnType("numeric(9,4)");
        modelBuilder.Entity<CateringProposalLineRow>().Property(x => x.Choices).HasColumnType("jsonb");
        modelBuilder.Entity<CateringFulfillmentLineRow>().Property(x => x.Choices).HasColumnType("jsonb");
        modelBuilder.Entity<CateringItemRow>().Property(x => x.ChoiceGroups).HasColumnType("jsonb");
        modelBuilder.Entity<CateringItemRow>().Property(x => x.Equipment).HasColumnType("jsonb");
        modelBuilder.Entity<CateringProposalVersionRow>().Property(x => x.ChargeTaxes).HasColumnType("jsonb");
        modelBuilder.Entity<CateringFulfillmentRow>().Property(x => x.ChargeTaxes).HasColumnType("jsonb");
        // Charges (0174, Sprint 4.1).
        modelBuilder.Entity<CateringProposalVersionRow>().Property(x => x.Charges).HasColumnType("jsonb");
        modelBuilder.Entity<CateringFulfillmentRow>().Property(x => x.Charges).HasColumnType("jsonb");
        // Revision field changes (0172, Sprint 3.1).
        modelBuilder.Entity<CateringFulfillmentRevisionRow>().Property(x => x.Changes).HasColumnType("jsonb");
        modelBuilder.Entity<CateringProposalLineRow>(e =>
        {
            e.ToTable("proposal_lines", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ProposalVersionId);
            e.HasOne<CateringProposalVersionRow>().WithMany().HasForeignKey(x => x.ProposalVersionId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<CateringFulfillmentRow>(e =>
        {
            e.ToTable("fulfillments", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Status);
            e.HasOne<CateringBookingRow>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CateringAccountRow>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CateringContactRow>().WithMany().HasForeignKey(x => x.ContactId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<CateringFulfillmentLineRow>(e =>
        {
            e.ToTable("fulfillment_lines", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.FulfillmentId);
            e.HasOne<CateringFulfillmentRow>().WithMany().HasForeignKey(x => x.FulfillmentId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<CateringFulfillmentRevisionRow>(e =>
        {
            e.ToTable("fulfillment_revisions", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.FulfillmentId, x.Revision }).IsUnique();
            e.HasOne<CateringFulfillmentRow>().WithMany().HasForeignKey(x => x.FulfillmentId).OnDelete(DeleteBehavior.Restrict);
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
            e.Property(x => x.ColdTempF).HasPrecision(5, 1);
            e.Property(x => x.HotTempF).HasPrecision(5, 1);
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
                property.SetColumnName(ToSnakeCase(property.Name));
        }

        // Every row that carries a business is invisible to any other business, whatever the query says.
        foreach (var entity in modelBuilder.Model.GetEntityTypes().Where(t => typeof(ICateringTenantRow).IsAssignableFrom(t.ClrType)))
        {
            typeof(CateringDbContext)
                .GetMethod(nameof(ApplyTenantFilter), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .MakeGenericMethod(entity.ClrType)
                .Invoke(this, [modelBuilder]);
        }

        // After snake_case, so Version stays xmin and is not a column the scripts do not have.
        modelBuilder.Entity<CateringLocationRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        modelBuilder.Entity<CateringItemRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        modelBuilder.Entity<CateringBookingRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        modelBuilder.Entity<CateringProposalVersionRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        modelBuilder.Entity<CateringFulfillmentRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
        modelBuilder.Entity<CateringSpecialMenuRow>().Property(x => x.Version).HasColumnName("xmin").IsRowVersion();
    }

    /// <summary>
    /// Inside the request's transaction: drop to the role that cannot bypass row-level security and name the business, both
    /// transaction-local (SET LOCAL ROLE, set_config(.., true)). Provisioning calls it again for the business it has just created.
    /// </summary>
    public async Task UseBusinessAsync(Guid businessId, CancellationToken ct)
    {
        await Database.ExecuteSqlRawAsync("SET LOCAL ROLE geek_catering_app", [], ct);
        await Database.ExecuteSqlRawAsync("SELECT set_config('app.business_id', {0}, true)", [businessId.ToString()], ct);
    }

    private void ApplyTenantFilter<T>(ModelBuilder modelBuilder) where T : class, ICateringTenantRow
    {
        Expression<Func<T, bool>> filter = x => x.BusinessId == CurrentBusinessId;
        modelBuilder.Entity<T>().HasQueryFilter(filter);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampBusiness();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampBusiness();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>A new row takes the active business. A row that names a different one is a bug, not a request, so it throws.</summary>
    private void StampBusiness()
    {
        foreach (var entry in ChangeTracker.Entries<ICateringTenantRow>().Where(e => e.State == EntityState.Added))
        {
            if (tenant.BusinessId is not { } business)
                throw new InvalidOperationException("A catering row cannot be saved without an active business.");
            if (entry.Entity.BusinessId != Guid.Empty && entry.Entity.BusinessId != business)
                throw new InvalidOperationException("A catering row belongs to a different business than the active one.");
            entry.Entity.BusinessId = business;
        }
        // Sprint 3.1: a new revision records who saved it, from the request, unless the caller set it.
        foreach (var entry in ChangeTracker.Entries<CateringFulfillmentRevisionRow>().Where(e => e.State == EntityState.Added))
        {
            entry.Entity.AuthorId ??= tenant.AuthorId;
            entry.Entity.AuthorName ??= tenant.AuthorId is null ? null : tenant.AuthorName;
        }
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
