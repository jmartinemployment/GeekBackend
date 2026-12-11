using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// The sender's side of geek_publishing.posts (GeekAPI's Scheduler). A post is taken from scheduled to
/// publishing by one atomic claim on its state and its time, held once for the whole send, and finished only by
/// the sender holding it. A post whose sender's hold lapsed is failed, never sent again: it may have reached the network.
/// </summary>
public sealed class PostSendingRepository(IDbConnectionFactory db) : IPostSendingStore
{
    public async Task<Result<IReadOnlyList<SenderPost>>> ListForSenderAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<SenderRow>(new CommandDefinition("""
            SELECT id AS Id, workspace_id AS WorkspaceId, status AS Status, platform AS Platform, post_type AS PostType,
                   scheduled_for AS ScheduledFor, prepared_at AS PreparedAt, claimed_until AS ClaimedUntil
              FROM geek_publishing.posts
             WHERE status IN ('scheduled', 'publishing')
             ORDER BY scheduled_for, id;
            """, cancellationToken: ct));
        return Result<IReadOnlyList<SenderPost>>.Success(rows.Select(r => new SenderPost(
            r.Id, r.WorkspaceId, r.Status, r.Platform, r.PostType, Utc(r.ScheduledFor), Utc(r.PreparedAt), Utc(r.ClaimedUntil))).ToList());
    }

    public async Task<Result<PostForSending>> ReadScheduledAsync(Guid postId, ReadScheduledPostCommand command, CancellationToken ct = default)
    {
        if (postId == Guid.Empty) return Invalid<PostForSending>("A post is required.");
        if (command is null || command.ScheduledFor == default) return Invalid<PostForSending>("The post's time is required.");

        await using var conn = await OpenAsync(db, ct);
        var post = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition($"""
            SELECT {PostRepository.Columns}
              FROM geek_publishing.posts
             WHERE id = @postId
               AND status = 'scheduled'
               AND scheduled_for = @ScheduledFor;
            """, new { postId, ScheduledFor = command.ScheduledFor.ToUniversalTime() }, cancellationToken: ct));
        if (post is null) return NotFound<PostForSending>("No post is scheduled for that time with that id.");
        return await WithAccountAsync(conn, null, post, ct);
    }

    public async Task<Result<Post>> PrepareAsync(Guid postId, PreparePostCommand command, CancellationToken ct = default)
    {
        if (postId == Guid.Empty) return Invalid<Post>("A post is required.");
        if (command is null || command.ScheduledFor == default) return Invalid<Post>("The post's time is required.");
        if (PlatformIdProblem(command.PlatformMediaId, "Meta's id for the Reel") is { } problem) return Invalid<Post>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition($"""
            UPDATE geek_publishing.posts
               SET platform_media_id = @PlatformMediaId,
                   prepared_at = now()
             WHERE id = @postId
               AND status = 'scheduled'
               AND scheduled_for = @ScheduledFor
               AND platform_media_id IS NULL
            RETURNING {PostRepository.Columns};
            """, new { postId, ScheduledFor = command.ScheduledFor.ToUniversalTime(), PlatformMediaId = command.PlatformMediaId.Trim() },
            cancellationToken: ct));
        if (row is not null) return Result<Post>.Success(row.ToModel());

        var current = await ReadAsync(conn, postId, ct);
        if (current is null) return NotFound<Post>("No post has that id.");
        if (current.Status != PostStatuses.Scheduled) return Conflict<Post>($"The post is {current.Status}, not scheduled. Nothing was written.");
        return current.PlatformMediaId is not null
            ? Conflict<Post>("The post was prepared already. Nothing was written.")
            : Conflict<Post>("The post was moved to another time. Nothing was written.");
    }

    public async Task<Result<PostForSending>> ClaimAsync(Guid postId, ClaimPostCommand command, CancellationToken ct = default)
    {
        if (postId == Guid.Empty) return Invalid<PostForSending>("A post is required.");
        if (command is null) return Invalid<PostForSending>("A claim is required.");
        if (LockProblem(command.ClaimId) is { } claimProblem) return Invalid<PostForSending>(claimProblem);
        if (LeaseProblem(command.ClaimSeconds) is { } leaseProblem) return Invalid<PostForSending>(leaseProblem);
        if (command.ScheduledFor == default) return Invalid<PostForSending>("The post's time is required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var post = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition($"""
            UPDATE geek_publishing.posts
               SET status = 'publishing',
                   claim_id = @ClaimId,
                   claimed_until = now() + @ClaimSeconds * interval '1 second',
                   error_message = NULL,
                   failure_kind = NULL
             WHERE id = @postId
               AND ((status = 'scheduled' AND scheduled_for = @ScheduledFor)
                    OR (@Again AND status = 'failed' AND failure_kind = ANY(@TryAgain)))
            RETURNING {PostRepository.Columns};
            """, new { postId, command.ClaimId, command.ClaimSeconds, ScheduledFor = command.ScheduledFor.ToUniversalTime(), command.Again, TryAgain = PostFailureKinds.TryAgain.ToArray() },
            tx, cancellationToken: ct));
        if (post is null)
        {
            await tx.RollbackAsync(ct);
            var current = await ReadAsync(conn, postId, ct);
            if (current is null) return NotFound<PostForSending>("No post has that id.");
            if (current.Status == PostStatuses.Scheduled)
                return Conflict<PostForSending>("The post was moved to another time. Nothing was written.");
            return command.Again && current.Status == PostStatuses.Failed
                ? Conflict<PostForSending>("The post failed in a way whose cause must be fixed first: delete it, and schedule its draft again. Nothing was written.")
                : Conflict<PostForSending>($"The post is {current.Status}, not scheduled. Nothing was written.");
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

    public async Task<Result<Post>> FinishAsync(Guid postId, FinishPostCommand command, CancellationToken ct = default)
    {
        if (postId == Guid.Empty) return Invalid<Post>("A post is required.");
        if (command is null) return Invalid<Post>("An outcome is required.");
        if (LockProblem(command.ClaimId) is { } claimProblem) return Invalid<Post>(claimProblem);
        if (command.Status != PostStatuses.Failed && command.FailureKind is not null)
            return Invalid<Post>("Only a failed post says why it failed.");
        if (command.FailureKind is not null && !PostFailureKinds.All.Contains(command.FailureKind))
            return Invalid<Post>($"A failure is {string.Join(", ", PostFailureKinds.All)}.");
        if (command.Status == PostStatuses.Published)
        {
            if (!Blank(command.Error)) return Invalid<Post>("A published post carries no error.");
            if (command.PlatformPostId is not null && PlatformIdProblem(command.PlatformPostId, "The network's id for the post") is { } idProblem)
                return Invalid<Post>(idProblem);
        }
        else if (command.Status == PostStatuses.Failed)
        {
            if (Blank(command.Error)) return Invalid<Post>("A failure says what failed.");
            if (command.PlatformPostId is not null) return Invalid<Post>("Only a published post has the network's id.");
        }
        else if (command.Status == PostStatuses.NotSent)
        {
            if (!Blank(command.Error)) return Invalid<Post>("A demo post that was not sent carries no error.");
            if (command.PlatformPostId is not null) return Invalid<Post>("Only a published post has the network's id.");
        }
        else
        {
            return Invalid<Post>("A sent post is published, failed, or not sent (a demo post).");
        }

        if (command.FirstCommentStatus is not null && !FirstCommentStatuses.All.Contains(command.FirstCommentStatus))
            return Invalid<Post>($"A first comment status is one of {string.Join(", ", FirstCommentStatuses.All)}.");
        if (command.FirstCommentPlatformId is not null && PlatformIdProblem(command.FirstCommentPlatformId, "The network's id for the first comment") is { } commentIdProblem)
            return Invalid<Post>(commentIdProblem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition($"""
            UPDATE geek_publishing.posts
               SET status = @Status,
                   published_at = CASE WHEN @Status = 'published' THEN now() END,
                   platform_post_id = @PlatformPostId,
                   error_message = @Error,
                   failure_kind = @FailureKind,
                   first_comment_platform_id = COALESCE(@FirstCommentPlatformId, first_comment_platform_id),
                   first_comment_status = COALESCE(@FirstCommentStatus, first_comment_status),
                   claim_id = NULL,
                   claimed_until = NULL
             WHERE id = @postId
               AND status = 'publishing'
               AND claim_id = @ClaimId
            RETURNING {PostRepository.Columns};
            """,
            new
            {
                postId,
                command.ClaimId,
                command.Status,
                PlatformPostId = command.PlatformPostId?.Trim(),
                Error = Blank(command.Error) ? null : command.Error!.Trim(),
                FailureKind = command.Status == PostStatuses.Failed ? command.FailureKind ?? PostFailureKinds.Other : null,
                FirstCommentPlatformId = command.FirstCommentPlatformId?.Trim(),
                command.FirstCommentStatus,
            },
            cancellationToken: ct));
        if (row is not null) return Result<Post>.Success(row.ToModel());
        return await ClaimLostAsync<Post>(conn, postId, ct);
    }

    public async Task<Result<IReadOnlyList<Post>>> FailStaleAsync(FailStalePostsCommand command, CancellationToken ct = default)
    {
        if (command is null || Blank(command.Error)) return Invalid<IReadOnlyList<Post>>("A failure says what failed.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<PostRepository.PostRow>(new CommandDefinition($"""
            UPDATE geek_publishing.posts
               SET status = 'failed',
                   error_message = @Error,
                   failure_kind = 'other',
                   claim_id = NULL,
                   claimed_until = NULL
             WHERE status = 'publishing'
               AND claimed_until < now()
            RETURNING {PostRepository.Columns};
            """, new { Error = command.Error.Trim() }, cancellationToken: ct));
        return Result<IReadOnlyList<Post>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    /// <summary>The post with its account's tokens. A post whose account is gone is a conflict: it cannot be sent.</summary>
    private static async Task<Result<PostForSending>> WithAccountAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, PostRepository.PostRow post, CancellationToken ct)
    {
        if (post.AccountId is not { } accountId) return Conflict<PostForSending>("The post has no account to be sent through.");
        var account = await SocialAccountRepository.ReadTokensAsync(conn, tx, post.WorkspaceId, accountId, ct);
        return account is null
            ? Conflict<PostForSending>("The post's account is no longer connected.")
            : Result<PostForSending>.Success(new PostForSending(post.ToModel(), account));
    }

    private static async Task<Result<T>> ClaimLostAsync<T>(NpgsqlConnection conn, Guid postId, CancellationToken ct)
    {
        var current = await ReadAsync(conn, postId, ct);
        if (current is null) return NotFound<T>("No post has that id.");
        return Result<T>.Failure(
            current.Status == PostStatuses.Publishing
                ? "Another sender holds the post. Nothing was written."
                : $"The post is {current.Status}; the claim is gone. Nothing was written.",
            StoreFailureCodes.LockLost);
    }

    private static Task<PostRepository.PostRow?> ReadAsync(NpgsqlConnection conn, Guid postId, CancellationToken ct) =>
        conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition(
            $"SELECT {PostRepository.Columns} FROM geek_publishing.posts WHERE id = @postId;",
            new { postId }, cancellationToken: ct));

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
        public Guid WorkspaceId { get; init; }
        public string Status { get; init; } = "";
        public string Platform { get; init; } = "";
        public string PostType { get; init; } = "";
        public DateTime ScheduledFor { get; init; }
        public DateTime? PreparedAt { get; init; }
        public DateTime? ClaimedUntil { get; init; }
    }
}
