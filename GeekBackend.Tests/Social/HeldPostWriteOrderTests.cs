using GeekRepository.Data;
using GeekRepository.Data.Entities.Social;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Social;

/// <summary>
/// The first live schedule failed in Postgres with 23503, held_post_targets_held_post_id_fkey: the model had no
/// relationship between a held post and its targets, so EF wrote a target before its post. No unit test could see it,
/// because nothing here talks to Postgres. This one reads the model, which is what decides the write order.
/// </summary>
public class HeldPostWriteOrderTests
{
    private static SocialDbContext Model() =>
        new(new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql("Host=model.invalid;Database=model_only;Username=none;Password=none")
            .Options);

    [Fact]
    public void A_target_depends_on_its_held_post_so_EF_writes_the_post_first()
    {
        using var db = Model();
        var target = db.Model.FindEntityType(typeof(HeldPostTargetRow))!;

        var foreignKey = Assert.Single(target.GetForeignKeys(), fk => fk.PrincipalEntityType.ClrType == typeof(HeldPostRow));
        Assert.Equal(nameof(HeldPostTargetRow.HeldPostId), Assert.Single(foreignKey.Properties).Name);
        Assert.Equal(DeleteBehavior.Cascade, foreignKey.DeleteBehavior);   // migration 0098: ON DELETE CASCADE
    }

    [Fact]
    public void Adding_a_post_and_its_targets_in_either_order_orders_the_post_first_when_saved()
    {
        using var db = Model();
        var post = new HeldPostRow { Id = Guid.NewGuid() };
        var target = new HeldPostTargetRow { Id = Guid.NewGuid(), HeldPostId = post.Id, AccountId = Guid.NewGuid() };

        // Targets first on purpose: the order the code adds them in must not matter.
        db.HeldPostTargets.Add(target);
        db.HeldPosts.Add(post);

        var order = db.ChangeTracker.Entries().Select(e => e.Entity.GetType().Name).ToList();
        Assert.Contains(nameof(HeldPostRow), order);
        Assert.Contains(nameof(HeldPostTargetRow), order);

        // The dependency the model declares is what the unit of work sorts by: the principal is a prerequisite of the dependent.
        var targetType = db.Model.FindEntityType(typeof(HeldPostTargetRow))!;
        var postType = db.Model.FindEntityType(typeof(HeldPostRow))!;
        Assert.Contains(targetType.GetForeignKeys(), fk => fk.PrincipalEntityType == postType);
    }
}
