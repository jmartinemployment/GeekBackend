using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using GeekRepository.Data.Entities.Video;
using GeekRepository.Infrastructure.Video;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Data;

/// <summary>
/// The geek_video schema, served to GeekAPI through repo/video/*.
/// Created and maintained by Migrations/Sql/0152_geek_video_schema.sql (no EF migrations).
/// </summary>
public sealed class VideoDbContext(DbContextOptions<VideoDbContext> options, IVideoTenant tenant) : DbContext(options)
{
    public const string Schema = "geek_video";

    /// <summary>The active workspace, or Guid.Empty when none (matching no row in global query filters).</summary>
    public Guid CurrentWorkspaceId => tenant.WorkspaceId ?? Guid.Empty;

    public DbSet<TenantBrandRow> TenantBrands => Set<TenantBrandRow>();
    public DbSet<VideoProjectRow> VideoProjects => Set<VideoProjectRow>();
    public DbSet<VideoStoryboardRow> VideoStoryboards => Set<VideoStoryboardRow>();
    public DbSet<VideoShortRow> VideoShorts => Set<VideoShortRow>();
    public DbSet<RenderJobRow> RenderJobs => Set<RenderJobRow>();
    public DbSet<TenantRenderQuotaRow> TenantRenderQuotas => Set<TenantRenderQuotaRow>();
    public DbSet<BillingOutboxEventRow> BillingOutboxEvents => Set<BillingOutboxEventRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TenantBrandRow>(e =>
        {
            e.ToTable("tenant_brands", Schema);
            e.HasKey(x => x.WorkspaceId);
            e.Property(x => x.WorkspaceId).ValueGeneratedNever();
            e.HasIndex(x => x.Slug).IsUnique();
            e.HasIndex(x => x.CustomDomain).IsUnique();
            e.Property(x => x.ThemeTokensJson).HasColumnType("jsonb");
            e.Property(x => x.BrandAssetsJson).HasColumnType("jsonb");
        });

        modelBuilder.Entity<VideoProjectRow>(e =>
        {
            e.ToTable("video_projects", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.WorkspaceId, x.Id }).IsUnique();
            e.HasIndex(x => new { x.WorkspaceId, x.UpdatedAt, x.Id });
            e.HasIndex(x => new { x.WorkspaceId, x.Status });
        });

        modelBuilder.Entity<VideoStoryboardRow>(e =>
        {
            e.ToTable("video_storyboards", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.VideoProjectId).IsUnique();
            e.HasIndex(x => new { x.WorkspaceId, x.VideoProjectId });
            e.Property(x => x.TagsJson).HasColumnType("jsonb");
            e.Property(x => x.ScenesJson).HasColumnType("jsonb");
            e.Property(x => x.GuardrailReportJson).HasColumnType("jsonb");
            e.HasOne<VideoProjectRow>()
                .WithOne()
                .HasPrincipalKey<VideoProjectRow>(p => new { p.WorkspaceId, p.Id })
                .HasForeignKey<VideoStoryboardRow>(s => new { s.WorkspaceId, s.VideoProjectId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<VideoShortRow>(e =>
        {
            e.ToTable("video_shorts", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.WorkspaceId, x.Id }).IsUnique();
            e.HasIndex(x => new { x.WorkspaceId, x.VideoProjectId, x.CreatedAt, x.Id });
            e.Property(x => x.SceneIdsJson).HasColumnType("jsonb");
            e.HasOne<VideoProjectRow>()
                .WithMany()
                .HasPrincipalKey(p => new { p.WorkspaceId, p.Id })
                .HasForeignKey(s => new { s.WorkspaceId, s.VideoProjectId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RenderJobRow>(e =>
        {
            e.ToTable("render_jobs", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.WorkspaceId, x.VideoProjectId, x.CreatedAt, x.Id });
            e.Property(x => x.RenderSpecJson).HasColumnType("jsonb");
            e.HasOne<VideoProjectRow>()
                .WithMany()
                .HasPrincipalKey(p => new { p.WorkspaceId, p.Id })
                .HasForeignKey(j => new { j.WorkspaceId, j.VideoProjectId })
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<VideoShortRow>()
                .WithMany()
                .HasPrincipalKey(s => new { s.WorkspaceId, s.Id })
                .HasForeignKey(j => new { j.WorkspaceId, j.VideoShortId })
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TenantRenderQuotaRow>(e =>
        {
            e.ToTable("tenant_render_quotas", Schema);
            e.HasKey(x => x.WorkspaceId);
            e.Property(x => x.WorkspaceId).ValueGeneratedNever();
        });

        modelBuilder.Entity<BillingOutboxEventRow>(e =>
        {
            e.ToTable("billing_outbox_events", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.RenderJobId).IsUnique();
            e.HasIndex(x => new { x.WorkspaceId, x.CreatedAt, x.Id });
            e.Property(x => x.PayloadJson).HasColumnType("jsonb");
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }
        }

        foreach (var entity in modelBuilder.Model.GetEntityTypes()
                     .Where(t => typeof(IVideoTenantRow).IsAssignableFrom(t.ClrType)))
        {
            typeof(VideoDbContext)
                .GetMethod(nameof(ApplyTenantFilter), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(entity.ClrType)
                .Invoke(this, [modelBuilder]);
        }

        modelBuilder.Entity<VideoProjectRow>().Property(x => x.Version).IsConcurrencyToken();
        modelBuilder.Entity<VideoStoryboardRow>().Property(x => x.Version).IsConcurrencyToken();
        modelBuilder.Entity<VideoShortRow>().Property(x => x.UpdatedAt).IsConcurrencyToken();
        modelBuilder.Entity<RenderJobRow>().Property(x => x.Status).IsConcurrencyToken();
    }

    /// <summary>
    /// Drops to the non-bypass role <c>geek_video_app</c> for the current transaction (without setting a workspace).
    /// Used on public host-lookup and worker paths that run via narrow SECURITY DEFINER functions.
    /// </summary>
    public Task SetAppRoleAsync(CancellationToken ct) =>
        Database.ExecuteSqlRawAsync("SET LOCAL ROLE geek_video_app", [], ct);

    /// <summary>
    /// Inside the request's transaction: drops to <c>geek_video_app</c> (cannot bypass RLS) and sets transaction-local
    /// <c>app.workspace_id</c> (0152_geek_video_schema.sql).
    /// </summary>
    public async Task UseWorkspaceAsync(Guid workspaceId, CancellationToken ct)
    {
        await Database.ExecuteSqlRawAsync("SET LOCAL ROLE geek_video_app", [], ct);
        await Database.ExecuteSqlRawAsync("SELECT set_config('app.workspace_id', {0}, true)", [workspaceId.ToString()], ct);
    }

    private void ApplyTenantFilter<T>(ModelBuilder modelBuilder) where T : class, IVideoTenantRow
    {
        Expression<Func<T, bool>> filter = x => x.WorkspaceId == CurrentWorkspaceId;
        modelBuilder.Entity<T>().HasQueryFilter(filter);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampAndValidateWorkspace();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampAndValidateWorkspace();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void StampAndValidateWorkspace()
    {
        foreach (var entry in ChangeTracker.Entries<IVideoTenantRow>()
                     .Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (tenant.WorkspaceId is not { } workspace || workspace == Guid.Empty)
                throw new InvalidOperationException("A video row cannot be saved without an active workspace.");

            if (entry.State == EntityState.Added)
            {
                if (entry.Entity.WorkspaceId != Guid.Empty && entry.Entity.WorkspaceId != workspace)
                    throw new InvalidOperationException("A video row belongs to a different workspace than the active one.");
                entry.Entity.WorkspaceId = workspace;
            }
            else if (entry.Entity.WorkspaceId != workspace)
            {
                throw new InvalidOperationException("A video row cannot be moved to a different workspace.");
            }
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
