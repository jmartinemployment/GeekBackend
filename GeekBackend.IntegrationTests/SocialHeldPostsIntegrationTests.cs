extern alias GeekRepo;

using GeekApplication.Models.Social;
using GeekRepo::GeekRepository.Data;
using GeekRepo::GeekRepository.Infrastructure;
using GeekRepo::GeekRepository.Repositories.Social;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// The held-post statements against a real Postgres: a post and its targets are stored together and only for the
/// tenant that owns the accounts; two claims of one post have one winner; a cancel loses to a claim; a post is finished
/// only in the state its targets add up to; a restart's stale claim is failed without anything being sent again; and
/// the rolling purge removes finished held posts and never a queued one. Runs only with TEST_DATABASE_URL set, exactly
/// as <see cref="SocialSchemaIntegrationTests"/> does; without a database each test returns at once and proves nothing.
/// </summary>
public sealed class SocialHeldPostsIntegrationTests
{
    private static readonly DateTime T0 = new(2026, 11, 9, 15, 0, 0, DateTimeKind.Utc);

    private sealed class MovableClock : TimeProvider
    {
        public DateTime Now { get; set; } = T0;

        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    private static SocialRepository NewRepository()
    {
        var url = IntegrationTestConfig.DatabaseUrl!;
        var options = new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(url).Options;
        return new SocialRepository(new SocialDbContext(options), new NpgsqlConnectionFactory(url), new MovableClock(), NullLogger<SocialRepository>.Instance);
    }

    private static Guid EnsureTenant(string ownerId)
    {
        var owner = Guid.Parse(ownerId);
        var repo = NewRepository();
        var found = repo.GetTenantByOwnerAsync(owner).GetAwaiter().GetResult();
        if (found.IsSuccess) return found.Value!.Id;
        Assert.Equal(SocialFailureCodes.NotFound, found.ErrorCode);
        var created = repo.CreateTenantAsync(new CreateSocialTenantCommand { OwnerUserId = owner, Name = "Held post test tenant" }).GetAwaiter().GetResult();
        Assert.True(created.IsSuccess, created.Error);
        return created.Value!.Id;
    }

    private static readonly Lazy<Guid> TenantOne = new(() => EnsureTenant("b0000000-0000-0000-0000-000000000001"));
    private static readonly Lazy<Guid> TenantTwo = new(() => EnsureTenant("b0000000-0000-0000-0000-000000000002"));

    private static async Task<SocialAccount> ConnectAsync(SocialRepository repo, Guid tenant, string platform = SocialPlatforms.Facebook)
    {
        var connected = await repo.ConnectAccountAsync(tenant, new ConnectSocialAccountCommand
        {
            Platform = platform,
            PlatformAccountId = $"held-{Guid.NewGuid():N}",
            DisplayName = "Held post test account",
            Token = new SocialEncryptedToken { Cipher = new byte[] { 1, 2, 3, 4 }, Iv = new byte[12], Tag = new byte[16], ExpiresAt = T0.AddDays(60) },
            ConnectedAt = T0,
        });
        Assert.True(connected.IsSuccess, connected.Error);
        return connected.Value!;
    }

    private static HoldPostCommand Hold(DateTime publishAt, params SocialAccount[] accounts) => new()
    {
        ActorUserId = "user-1",
        Text = "A held test post. Please ignore.",
        PublishAt = publishAt,
        // Real time, so the newest-first list always shows this run's posts first however many earlier runs left.
        At = DateTime.UtcNow,
        Targets = accounts.Select(a => new HoldPostTargetCommand
        {
            AccountId = a.Id,
            Kind = a.Platform == SocialPlatforms.Instagram ? SocialPostKinds.Image : SocialPostKinds.Text,
        }).ToList(),
    };

    private static async Task<HeldPost> HeldAsync(SocialRepository repo, Guid tenant, DateTime publishAt, params SocialAccount[] accounts)
    {
        var held = await repo.HoldPostAsync(tenant, Hold(publishAt, accounts));
        Assert.True(held.IsSuccess, held.Error);
        return held.Value!;
    }

    [Fact]
    public async Task A_post_and_its_targets_are_stored_queued_for_the_tenant_that_owns_the_accounts_and_for_no_other()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var repo = NewRepository();
        var mine = await ConnectAsync(repo, TenantOne.Value);
        var theirs = await ConnectAsync(repo, TenantTwo.Value);

        var held = await HeldAsync(repo, TenantOne.Value, T0.AddHours(2), mine);
        Assert.Equal(SocialHeldPostStatuses.Queued, held.Status);
        var target = Assert.Single(held.Targets);
        Assert.Equal(mine.Id, target.AccountId);
        Assert.Equal(SocialHeldTargetStatuses.Queued, target.Status);

        Assert.Contains((await repo.ListHeldPostsAsync(TenantOne.Value, 200)).Value!, p => p.Id == held.Id);
        Assert.DoesNotContain((await repo.ListHeldPostsAsync(TenantTwo.Value, 200)).Value!, p => p.Id == held.Id);

        // Another tenant's account is not found, and nothing at all is stored for the attempt.
        var before = (await repo.ListHeldPostsAsync(TenantOne.Value, 200)).Value!.Count;
        var refused = await repo.HoldPostAsync(TenantOne.Value, Hold(T0.AddHours(2), mine, theirs));
        Assert.Equal(SocialFailureCodes.NotFound, refused.ErrorCode);
        Assert.Equal(before, (await repo.ListHeldPostsAsync(TenantOne.Value, 200)).Value!.Count);

        // A held post is not another tenant's to cancel.
        var stranger = await repo.CancelHeldPostAsync(TenantTwo.Value, held.Id, new HeldPostAtCommand { At = T0 });
        Assert.Equal(SocialFailureCodes.NotFound, stranger.ErrorCode);
    }

    [Fact]
    public async Task Two_claims_of_one_post_have_one_winner_and_a_cancel_after_a_claim_is_a_conflict()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var repo = NewRepository();
        var account = await ConnectAsync(repo, TenantOne.Value);
        var held = await HeldAsync(repo, TenantOne.Value, T0.AddMinutes(30), account);

        var claims = await Task.WhenAll(
            NewRepository().ClaimHeldPostAsync(held.Id, new HeldPostAtCommand { At = T0.AddMinutes(30) }),
            NewRepository().ClaimHeldPostAsync(held.Id, new HeldPostAtCommand { At = T0.AddMinutes(30) }));
        Assert.Single(claims, c => c.IsSuccess);
        Assert.Single(claims, c => c.ErrorCode == SocialFailureCodes.Conflict);
        Assert.Equal(SocialHeldPostStatuses.Processing, claims.Single(c => c.IsSuccess).Value!.Status);

        var cancel = await repo.CancelHeldPostAsync(TenantOne.Value, held.Id, new HeldPostAtCommand { At = T0.AddMinutes(30) });
        Assert.Equal(SocialFailureCodes.Conflict, cancel.ErrorCode);
        Assert.Equal(SocialHeldPostStatuses.Processing, (await repo.ListHeldPostsAsync(TenantOne.Value, 200)).Value!.Single(p => p.Id == held.Id).Status);
    }

    [Fact]
    public async Task A_cancelled_post_is_finished_with_its_targets_cancelled_and_can_no_longer_be_claimed()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var repo = NewRepository();
        var account = await ConnectAsync(repo, TenantOne.Value);
        var held = await HeldAsync(repo, TenantOne.Value, T0.AddHours(1), account);

        var cancelled = await repo.CancelHeldPostAsync(TenantOne.Value, held.Id, new HeldPostAtCommand { At = T0 });
        Assert.True(cancelled.IsSuccess, cancelled.Error);
        Assert.Equal(SocialHeldPostStatuses.Cancelled, cancelled.Value!.Status);
        Assert.NotNull(cancelled.Value.FinishedAt);
        Assert.All(cancelled.Value.Targets, t => Assert.Equal(SocialHeldTargetStatuses.Cancelled, t.Status));

        Assert.Equal(SocialFailureCodes.Conflict, (await repo.ClaimHeldPostAsync(held.Id, new HeldPostAtCommand { At = T0.AddHours(1) })).ErrorCode);
        Assert.DoesNotContain((await repo.ListQueuedHeldPostsAsync()).Value!, p => p.Id == held.Id);
    }

    [Fact]
    public async Task A_post_finishes_only_in_the_state_its_targets_add_up_to_and_only_once_every_target_has_an_outcome()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var repo = NewRepository();
        var facebook = await ConnectAsync(repo, TenantOne.Value);
        var instagram = await ConnectAsync(repo, TenantOne.Value, SocialPlatforms.Instagram);
        var held = await HeldAsync(repo, TenantOne.Value, T0.AddMinutes(5), facebook, instagram);
        var claimed = (await repo.ClaimHeldPostAsync(held.Id, new HeldPostAtCommand { At = T0.AddMinutes(5) })).Value!;
        var first = claimed.Targets[0];
        var second = claimed.Targets[1];

        // A target with no outcome yet blocks the finish, loudly.
        Assert.Equal(SocialFailureCodes.Conflict, (await repo.FinishHeldPostAsync(held.Id, new FinishHeldPostCommand { Status = SocialHeldPostStatuses.Failed, At = T0.AddMinutes(6) })).ErrorCode);

        var began = await repo.RecordHeldTargetOutcomeAsync(held.Id, first.Id, new RecordHeldTargetOutcomeCommand { Status = SocialHeldTargetStatuses.Processing, At = T0.AddMinutes(5) });
        Assert.True(began.IsSuccess, began.Error);
        Assert.Equal(SocialHeldTargetStatuses.Processing, began.Value!.Status);

        // Only a published target names the platform's post, and it must.
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await repo.RecordHeldTargetOutcomeAsync(held.Id, first.Id,
            new RecordHeldTargetOutcomeCommand { Status = SocialHeldTargetStatuses.Published, At = T0.AddMinutes(6) })).ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await repo.RecordHeldTargetOutcomeAsync(held.Id, first.Id,
            new RecordHeldTargetOutcomeCommand { Status = SocialHeldTargetStatuses.Refused, PlatformPostId = "123", At = T0.AddMinutes(6) })).ErrorCode);

        var published = await repo.RecordHeldTargetOutcomeAsync(held.Id, first.Id,
            new RecordHeldTargetOutcomeCommand { Status = SocialHeldTargetStatuses.Published, PlatformPostId = "post-1", At = T0.AddMinutes(6) });
        Assert.True(published.IsSuccess, published.Error);
        Assert.Equal(T0.AddMinutes(5), published.Value!.AttemptedAt);

        // An outcome already recorded is not changed.
        Assert.Equal(SocialFailureCodes.Conflict, (await repo.RecordHeldTargetOutcomeAsync(held.Id, first.Id,
            new RecordHeldTargetOutcomeCommand { Status = SocialHeldTargetStatuses.Refused, FailureCode = "platform_rejected", At = T0.AddMinutes(7) })).ErrorCode);

        Assert.True((await repo.RecordHeldTargetOutcomeAsync(held.Id, second.Id,
            new RecordHeldTargetOutcomeCommand { Status = SocialHeldTargetStatuses.Refused, FailureCode = "platform_rejected", FailureText = "Meta said no.", At = T0.AddMinutes(7) })).IsSuccess);

        // One published and one refused is partly published, never published and never failed.
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await repo.FinishHeldPostAsync(held.Id, new FinishHeldPostCommand { Status = SocialHeldPostStatuses.Published, At = T0.AddMinutes(8) })).ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await repo.FinishHeldPostAsync(held.Id, new FinishHeldPostCommand { Status = SocialHeldPostStatuses.Failed, At = T0.AddMinutes(8) })).ErrorCode);
        var finished = await repo.FinishHeldPostAsync(held.Id, new FinishHeldPostCommand { Status = SocialHeldPostStatuses.PartlyPublished, At = T0.AddMinutes(8) });
        Assert.True(finished.IsSuccess, finished.Error);
        Assert.Equal(SocialHeldPostStatuses.PartlyPublished, finished.Value!.Status);
        Assert.Equal(T0.AddMinutes(8), finished.Value.FinishedAt);

        // A finished post cannot be finished again.
        Assert.Equal(SocialFailureCodes.Conflict, (await repo.FinishHeldPostAsync(held.Id, new FinishHeldPostCommand { Status = SocialHeldPostStatuses.PartlyPublished, At = T0.AddMinutes(9) })).ErrorCode);
    }

    [Fact]
    public async Task A_claim_a_restart_left_behind_is_failed_without_anything_being_sent_again_and_a_young_claim_is_left_alone()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var repo = NewRepository();
        var a = await ConnectAsync(repo, TenantOne.Value);
        var b = await ConnectAsync(repo, TenantOne.Value);

        var old = await HeldAsync(repo, TenantOne.Value, T0.AddMinutes(1), a, b);
        var oldClaim = (await repo.ClaimHeldPostAsync(old.Id, new HeldPostAtCommand { At = T0.AddMinutes(1) })).Value!;
        // The first target had begun; the second never did.
        Assert.True((await repo.RecordHeldTargetOutcomeAsync(old.Id, oldClaim.Targets[0].Id,
            new RecordHeldTargetOutcomeCommand { Status = SocialHeldTargetStatuses.Processing, At = T0.AddMinutes(1) })).IsSuccess);

        var young = await HeldAsync(repo, TenantOne.Value, T0.AddMinutes(20), a);
        Assert.True((await repo.ClaimHeldPostAsync(young.Id, new HeldPostAtCommand { At = T0.AddMinutes(20) })).IsSuccess);

        var stale = await repo.FailStaleHeldPostsAsync(new FailStaleHeldPostsCommand { ClaimedBefore = T0.AddMinutes(10), At = T0.AddMinutes(21) });
        Assert.True(stale.IsSuccess, stale.Error);
        Assert.Contains(old.Id, stale.Value!.HeldPostIds);
        Assert.DoesNotContain(young.Id, stale.Value.HeldPostIds);

        var listed = (await repo.ListHeldPostsAsync(TenantOne.Value, 200)).Value!;
        var failed = listed.Single(p => p.Id == old.Id);
        Assert.Equal(SocialHeldPostStatuses.Failed, failed.Status);
        Assert.Single(failed.Targets, t => t.Status == SocialHeldTargetStatuses.OutcomeUnknown && t.FailureCode == SocialFailureCodes.OutcomeUnknown);
        Assert.Single(failed.Targets, t => t.Status == SocialHeldTargetStatuses.Missed && t.FailureCode == SocialHeldFailureCodes.Interrupted);
        Assert.Equal(SocialHeldPostStatuses.Processing, listed.Single(p => p.Id == young.Id).Status);
    }

    [Fact]
    public async Task The_rolling_purge_deletes_a_finished_held_post_after_the_retention_and_never_a_queued_one()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var repo = NewRepository();
        var account = await ConnectAsync(repo, TenantOne.Value);

        var cancelled = await HeldAsync(repo, TenantOne.Value, T0.AddHours(1), account);
        Assert.True((await repo.CancelHeldPostAsync(TenantOne.Value, cancelled.Id, new HeldPostAtCommand { At = T0 })).IsSuccess);
        var queued = await HeldAsync(repo, TenantOne.Value, T0.AddDays(40), account);

        var tooSoon = await repo.PurgeExpiredAsync(T0 + SocialStepFailures.Retention - TimeSpan.FromMinutes(1));
        Assert.True(tooSoon.IsSuccess, tooSoon.Error);
        Assert.Contains((await repo.ListHeldPostsAsync(TenantOne.Value, 200)).Value!, p => p.Id == cancelled.Id);

        var purged = await repo.PurgeExpiredAsync(T0 + SocialStepFailures.Retention + TimeSpan.FromMinutes(1));
        Assert.True(purged.IsSuccess, purged.Error);
        Assert.True(purged.Value!.HeldPostsDeleted >= 1);
        var left = (await repo.ListHeldPostsAsync(TenantOne.Value, 200)).Value!;
        Assert.DoesNotContain(left, p => p.Id == cancelled.Id);
        Assert.Contains(left, p => p.Id == queued.Id);
    }
}
