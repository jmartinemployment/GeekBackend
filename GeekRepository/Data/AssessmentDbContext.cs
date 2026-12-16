using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Data;

/// <summary>
/// The geek_assessment schema (AI Readiness &amp; ROI Assessment), served to GeekAPI through
/// repo/assessment/*. Created and maintained by Migrations/Sql/0198_geek_assessment.sql
/// through SqlMigrationRunner, with no EF migrations. Every column is the snake_case of its
/// property name.
/// </summary>
public sealed class AssessmentDbContext(DbContextOptions<AssessmentDbContext> options) : DbContext(options)
{
    public const string Schema = "geek_assessment";

    public DbSet<AssessmentSubmissionRow> Submissions => Set<AssessmentSubmissionRow>();
    public DbSet<RecommendationOfferRow> RecommendationOffers => Set<RecommendationOfferRow>();
    public DbSet<PromptTemplateRow> PromptTemplates => Set<PromptTemplateRow>();
    public DbSet<EmailDeliveryRow> EmailDeliveries => Set<EmailDeliveryRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AssessmentSubmissionRow>(e =>
        {
            e.ToTable("submissions", Schema);
            e.HasKey(x => x.Id);
            e.Property(x => x.AnswersJson).HasColumnType("jsonb");
            e.HasIndex(x => x.UnsubscribeToken)
                .IsUnique()
                .HasDatabaseName("uq_submissions_unsubscribe_token");
            e.HasIndex(x => x.CreatedAt)
                .HasDatabaseName("ix_submissions_created_at");
        });

        modelBuilder.Entity<RecommendationOfferRow>(e =>
        {
            e.ToTable("recommendation_offers", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Slug).IsUnique();
        });

        modelBuilder.Entity<PromptTemplateRow>(e =>
        {
            e.ToTable("prompt_templates", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Slug).IsUnique();
        });

        modelBuilder.Entity<EmailDeliveryRow>(e =>
        {
            e.ToTable("email_deliveries", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.SubmissionId, x.Step })
                .IsUnique()
                .HasDatabaseName("uq_email_deliveries_submission_step");
            e.HasOne<AssessmentSubmissionRow>()
                .WithMany()
                .HasForeignKey(x => x.SubmissionId)
                .OnDelete(DeleteBehavior.NoAction);
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
                property.SetColumnName(VisitorsDbContext.ToSnakeCase(property.Name));
        }
    }
}

public sealed class AssessmentSubmissionRow
{
    public Guid Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string SourceChannel { get; set; } = string.Empty;
    public string? CampaignOrVideoId { get; set; }
    public string DeviceType { get; set; } = string.Empty;
    public string? BusinessName { get; set; }
    public string Department { get; set; } = string.Empty;
    public string AnswersJson { get; set; } = "{}";
    public int ReadinessScore { get; set; }
    public string ReadinessTier { get; set; } = string.Empty;
    public int EstimatedMonthlySavingsUsd { get; set; }
    public string RecommendedTrack { get; set; } = string.Empty;
    public string? Email { get; set; }
    public DateTimeOffset? EmailCapturedAt { get; set; }
    public Guid UnsubscribeToken { get; set; }
    public DateTimeOffset? UnsubscribedAt { get; set; }
    public bool ClickedCta { get; set; }
    public string? ClickedOfferSlug { get; set; }
    public DateTimeOffset? ClickedAt { get; set; }
}

public sealed class RecommendationOfferRow
{
    public Guid Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Track { get; set; } = string.Empty;
    public string Department { get; set; } = string.Empty;
    public string ReadinessTier { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string CtaLabel { get; set; } = string.Empty;
    public string TargetUrl { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool IsActive { get; set; }
}

public sealed class PromptTemplateRow
{
    public Guid Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Department { get; set; } = string.Empty;
    public string ReadinessTier { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string PromptText { get; set; } = string.Empty;
    public string RecommendedToolHint { get; set; } = string.Empty;
    public bool IsOnScreen { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; }
}

public sealed class EmailDeliveryRow
{
    public Guid Id { get; set; }
    public Guid SubmissionId { get; set; }
    public int Step { get; set; }
    public DateTimeOffset ScheduledFor { get; set; }
    public string? ProviderMessageId { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
