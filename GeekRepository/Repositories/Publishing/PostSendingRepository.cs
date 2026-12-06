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
/// The sender's side of geek_publishing.posts (GeekAPI's sender). A post is taken from scheduled to
/// publishing by one atomic claim on its state and its time, held once for the whole send, and finished only by
/// the sender holding it. A post whose sender's hold lapsed is failed, never sent again: it may have reached the network.
/// </summary>
public sealed class PostSendingRepository(IDbConnectionFactory db) : IPostSendingStore
{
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
                   claimed_until = now() + @ClaimSeconds * interval '1 second'
             WHERE id = @postId
               AND status = 'scheduled'
               AND scheduled_for = @ScheduledFor
            RETURNING {PostRepository.Columns};
            """, new { postId, command.ClaimId, command.ClaimSeconds, ScheduledFor = command.ScheduledFor.ToUniversalTime() },
            tx, cancellationToken: ct));
        if (post is null)
        {
            await tx.RollbackAsync(ct);
            var current = await ReadAsync(conn, postId, ct);
            if (current is null) return NotFound<PostForSending>("No post has that id.");
            return current.Status == PostStatuses.Scheduled
                ? Conflict<PostForSending>("The post was moved to another time. Nothing was written.")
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

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition($"""
            UPDATE geek_publishing.posts
               SET status = @Status,
                   published_at = CASE WHEN @Status = 'published' THEN now() END,
                   platform_post_id = @PlatformPostId,
                   error_message = @Error,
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

}
