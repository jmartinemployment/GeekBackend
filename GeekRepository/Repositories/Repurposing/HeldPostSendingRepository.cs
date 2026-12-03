using Dapper;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Repurposing.RepurposingDb;

namespace GeekRepository.Repositories.Repurposing;

/// <summary>
/// The sender's side of geek_repurposing.held_posts (GeekAPI's publish scheduler, plan Step 6). A post is taken from scheduled to
/// publishing by one atomic claim on its state and its time, held for a lease the sender renews while it sends, and finished only by
/// the sender holding it. A post whose sender's hold lapsed is failed, never sent again: it may have reached the network.
/// </summary>
public sealed class HeldPostSendingRepository(IDbConnectionFactory db) : IHeldPostSendingStore
{
    public async Task<Result<IReadOnlyList<SenderHeldPost>>> ListForSenderAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<SenderRow>(new CommandDefinition("""
            SELECT id AS Id, tenant_id AS TenantId, status AS Status, platform AS Platform, post_type AS PostType,
                   scheduled_for AS ScheduledFor, prepared_at AS PreparedAt, claimed_until AS ClaimedUntil
              FROM geek_repurposing.held_posts
             WHERE status IN ('scheduled', 'publishing')
             ORDER BY scheduled_for, id;
            """, cancellationToken: ct));
        return Result<IReadOnlyList<SenderHeldPost>>.Success(rows.Select(r => new SenderHeldPost(
            r.Id, r.TenantId, r.Status, r.Platform, r.PostType, Utc(r.ScheduledFor), Utc(r.PreparedAt), Utc(r.ClaimedUntil))).ToList());
    }

    public async Task<Result<HeldPostForSending>> ReadScheduledAsync(Guid heldPostId, ReadScheduledHeldPostCommand command, CancellationToken ct = default)
    {
        if (heldPostId == Guid.Empty) return Invalid<HeldPostForSending>("A post is required.");
        if (command is null || command.ScheduledFor == default) return Invalid<HeldPostForSending>("The post's time is required.");

        await using var conn = await OpenAsync(db, ct);
        var post = await conn.QuerySingleOrDefaultAsync<HeldPostRepository.HeldPostRow>(new CommandDefinition($"""
            SELECT {HeldPostRepository.Columns}
              FROM geek_repurposing.held_posts
             WHERE id = @heldPostId
               AND status = 'scheduled'
               AND scheduled_for = @ScheduledFor;
            """, new { heldPostId, ScheduledFor = command.ScheduledFor.ToUniversalTime() }, cancellationToken: ct));
        if (post is null) return NotFound<HeldPostForSending>("No post is scheduled for that time with that id.");
        return await WithAccountAsync(conn, null, post, ct);
    }

    public async Task<Result<HeldPost>> PrepareAsync(Guid heldPostId, PrepareHeldPostCommand command, CancellationToken ct = default)
    {
        if (heldPostId == Guid.Empty) return Invalid<HeldPost>("A post is required.");
        if (command is null || command.ScheduledFor == default) return Invalid<HeldPost>("The post's time is required.");
        if (PlatformIdProblem(command.PlatformMediaId, "Meta's id for the Reel") is { } problem) return Invalid<HeldPost>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<HeldPostRepository.HeldPostRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.held_posts
               SET platform_media_id = @PlatformMediaId,
                   prepared_at = now()
             WHERE id = @heldPostId
               AND status = 'scheduled'
               AND scheduled_for = @ScheduledFor
               AND platform_media_id IS NULL
            RETURNING {HeldPostRepository.Columns};
            """, new { heldPostId, ScheduledFor = command.ScheduledFor.ToUniversalTime(), PlatformMediaId = command.PlatformMediaId.Trim() },
            cancellationToken: ct));
        if (row is not null) return Result<HeldPost>.Success(row.ToModel());

        var current = await ReadAsync(conn, heldPostId, ct);
        if (current is null) return NotFound<HeldPost>("No post has that id.");
        if (current.Status != HeldPostStatuses.Scheduled) return Conflict<HeldPost>($"The post is {current.Status}, not scheduled. Nothing was written.");
        return current.PlatformMediaId is not null
            ? Conflict<HeldPost>("The post was prepared already. Nothing was written.")
            : Conflict<HeldPost>("The post was moved to another time. Nothing was written.");
    }

    public async Task<Result<HeldPostForSending>> ClaimAsync(Guid heldPostId, ClaimHeldPostCommand command, CancellationToken ct = default)
    {
        if (heldPostId == Guid.Empty) return Invalid<HeldPostForSending>("A post is required.");
        if (command is null) return Invalid<HeldPostForSending>("A claim is required.");
        if (LockProblem(command.ClaimId) is { } claimProblem) return Invalid<HeldPostForSending>(claimProblem);
        if (LeaseProblem(command.ClaimSeconds) is { } leaseProblem) return Invalid<HeldPostForSending>(leaseProblem);
        if (command.ScheduledFor == default) return Invalid<HeldPostForSending>("The post's time is required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var post = await conn.QuerySingleOrDefaultAsync<HeldPostRepository.HeldPostRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.held_posts
               SET status = 'publishing',
                   claim_id = @ClaimId,
                   claimed_until = now() + @ClaimSeconds * interval '1 second'
             WHERE id = @heldPostId
               AND status = 'scheduled'
               AND scheduled_for = @ScheduledFor
            RETURNING {HeldPostRepository.Columns};
            """, new { heldPostId, command.ClaimId, command.ClaimSeconds, ScheduledFor = command.ScheduledFor.ToUniversalTime() },
            tx, cancellationToken: ct));
        if (post is null)
        {
            await tx.RollbackAsync(ct);
            var current = await ReadAsync(conn, heldPostId, ct);
            if (current is null) return NotFound<HeldPostForSending>("No post has that id.");
            return current.Status == HeldPostStatuses.Scheduled
                ? Conflict<HeldPostForSending>("The post was moved to another time. Nothing was written.")
                : Conflict<HeldPostForSending>($"The post is {current.Status}, not scheduled. Nothing was written.");
        }

        var claimed = await WithAccountAsync(conn, tx, post, ct);
        if (!claimed.IsSuccess)
        {
            await tx.RollbackAsync(ct);
            return claimed;
        }

        await tx.CommitAsync(ct);
        return claimed;
    }

    public async Task<Result<HeldPost>> RenewClaimAsync(Guid heldPostId, RenewHeldPostClaimCommand command, CancellationToken ct = default)
    {
        if (heldPostId == Guid.Empty) return Invalid<HeldPost>("A post is required.");
        if (command is null) return Invalid<HeldPost>("A renewal is required.");
        if (LockProblem(command.ClaimId) is { } claimProblem) return Invalid<HeldPost>(claimProblem);
        if (LeaseProblem(command.ClaimSeconds) is { } leaseProblem) return Invalid<HeldPost>(leaseProblem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<HeldPostRepository.HeldPostRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.held_posts
               SET claimed_until = now() + @ClaimSeconds * interval '1 second'
             WHERE id = @heldPostId
               AND status = 'publishing'
               AND claim_id = @ClaimId
            RETURNING {HeldPostRepository.Columns};
            """, new { heldPostId, command.ClaimId, command.ClaimSeconds }, cancellationToken: ct));
        if (row is not null) return Result<HeldPost>.Success(row.ToModel());
        return await ClaimLostAsync<HeldPost>(conn, heldPostId, ct);
    }

    public async Task<Result<HeldPost>> FinishAsync(Guid heldPostId, FinishHeldPostCommand command, CancellationToken ct = default)
    {
        if (heldPostId == Guid.Empty) return Invalid<HeldPost>("A post is required.");
        if (command is null) return Invalid<HeldPost>("An outcome is required.");
        if (LockProblem(command.ClaimId) is { } claimProblem) return Invalid<HeldPost>(claimProblem);
        if (command.Status == HeldPostStatuses.Published)
        {
            if (!Blank(command.Error)) return Invalid<HeldPost>("A published post carries no error.");
            if (command.PlatformPostId is not null && PlatformIdProblem(command.PlatformPostId, "The network's id for the post") is { } idProblem)
                return Invalid<HeldPost>(idProblem);
        }
        else if (command.Status == HeldPostStatuses.Failed)
        {
            if (Blank(command.Error)) return Invalid<HeldPost>("A failure says what failed.");
            if (command.PlatformPostId is not null) return Invalid<HeldPost>("Only a published post has the network's id.");
        }
        else
        {
            return Invalid<HeldPost>("A sent post is published or failed.");
        }

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<HeldPostRepository.HeldPostRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.held_posts
               SET status = @Status,
                   published_at = CASE WHEN @Status = 'published' THEN now() END,
                   platform_post_id = @PlatformPostId,
                   error_message = @Error,
                   claim_id = NULL,
                   claimed_until = NULL
             WHERE id = @heldPostId
               AND status = 'publishing'
               AND claim_id = @ClaimId
            RETURNING {HeldPostRepository.Columns};
            """,
            new
            {
                heldPostId,
                command.ClaimId,
                command.Status,
                PlatformPostId = command.PlatformPostId?.Trim(),
                Error = Blank(command.Error) ? null : command.Error!.Trim(),
            },
            cancellationToken: ct));
        if (row is not null) return Result<HeldPost>.Success(row.ToModel());
        return await ClaimLostAsync<HeldPost>(conn, heldPostId, ct);
    }

    public async Task<Result<IReadOnlyList<HeldPost>>> FailStaleAsync(FailStaleHeldPostsCommand command, CancellationToken ct = default)
    {
        if (command is null || Blank(command.Error)) return Invalid<IReadOnlyList<HeldPost>>("A failure says what failed.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<HeldPostRepository.HeldPostRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.held_posts
               SET status = 'failed',
                   error_message = @Error,
                   claim_id = NULL,
                   claimed_until = NULL
             WHERE status = 'publishing'
               AND claimed_until < now()
            RETURNING {HeldPostRepository.Columns};
            """, new { Error = command.Error.Trim() }, cancellationToken: ct));
        return Result<IReadOnlyList<HeldPost>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    /// <summary>The post with its account's tokens. A post whose account is gone is a conflict: it cannot be sent.</summary>
    private static async Task<Result<HeldPostForSending>> WithAccountAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, HeldPostRepository.HeldPostRow post, CancellationToken ct)
    {
        if (post.AccountId is not { } accountId) return Conflict<HeldPostForSending>("The post has no account to be sent through.");
        var account = await SocialAccountRepository.ReadTokensAsync(conn, tx, post.TenantId, accountId, ct);
        return account is null
            ? Conflict<HeldPostForSending>("The post's account is no longer connected.")
            : Result<HeldPostForSending>.Success(new HeldPostForSending(post.ToModel(), account));
    }

    private static async Task<Result<T>> ClaimLostAsync<T>(NpgsqlConnection conn, Guid heldPostId, CancellationToken ct)
    {
        var current = await ReadAsync(conn, heldPostId, ct);
        if (current is null) return NotFound<T>("No post has that id.");
        return Result<T>.Failure(
            current.Status == HeldPostStatuses.Publishing
                ? "Another sender holds the post. Nothing was written."
                : $"The post is {current.Status}; the claim is gone. Nothing was written.",
            RepurposingFailureCodes.LockLost);
    }

    private static Task<HeldPostRepository.HeldPostRow?> ReadAsync(NpgsqlConnection conn, Guid heldPostId, CancellationToken ct) =>
        conn.QuerySingleOrDefaultAsync<HeldPostRepository.HeldPostRow>(new CommandDefinition(
            $"SELECT {HeldPostRepository.Columns} FROM geek_repurposing.held_posts WHERE id = @heldPostId;",
            new { heldPostId }, cancellationToken: ct));

    /// <summary>A network's id for something: present, at most 255 characters (the column's width), and plain text.</summary>
    internal static string? PlatformIdProblem(string? id, string what)
    {
        if (Blank(id)) return $"{what} is required.";
        if (id!.Trim().Length > 255) return $"{what} is at most 255 characters.";
        if (HasControl(id)) return $"{what} cannot hold control characters.";
        return null;
    }

    private sealed class SenderRow
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public string Status { get; init; } = "";
        public string Platform { get; init; } = "";
        public string PostType { get; init; } = "";
        public DateTime ScheduledFor { get; init; }
        public DateTime? PreparedAt { get; init; }
        public DateTime? ClaimedUntil { get; init; }
    }
}
