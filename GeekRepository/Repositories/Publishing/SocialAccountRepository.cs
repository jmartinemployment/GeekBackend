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
/// geek_publishing.social_accounts over Dapper. The tokens are ciphertext GeekAPI wrote; this store keeps them and
/// hands them back only to GeekAPI's calls that send or revoke, never in a list. One platform account belongs to one workspace: a
/// connect by a second workspace is refused, and a workspace connecting its own account again replaces its tokens and clears its problem.
/// A demo connection is the demo account's workspace's alone: it holds no tokens, and its platform id is <c>demo-</c> and a new uuid,
/// which no network's id can be.
/// </summary>
public sealed class SocialAccountRepository(IDbConnectionFactory db, ILogger<SocialAccountRepository> logger) : ISocialAccountStore
{
    private const string ViewColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        platform AS Platform,
        platform_account_id AS PlatformAccountId,
        display_name AS DisplayName,
        demo AS Demo,
        (refresh_token IS NOT NULL) AS CanRenew,
        access_expires_at AS AccessExpiresAt,
        refresh_expires_at AS RefreshExpiresAt,
        status AS Status,
        status_reason AS StatusReason,
        connected_at AS ConnectedAt,
        updated_at AS UpdatedAt
        """;

    internal const string TokenColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        platform AS Platform,
        platform_account_id AS PlatformAccountId,
        display_name AS DisplayName,
        demo AS Demo,
        access_token AS AccessToken,
        refresh_token AS RefreshToken,
        access_expires_at AS AccessExpiresAt,
        refresh_expires_at AS RefreshExpiresAt,
        status AS Status,
        status_reason AS StatusReason,
        connected_at AS ConnectedAt,
        updated_at AS UpdatedAt,
        token_key_version AS TokenKeyVersion,
        platform_user_id AS PlatformUserId
        """;

    public async Task<Result<IReadOnlyList<SocialAccount>>> ListAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<SocialAccount>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<ViewRow>(new CommandDefinition($"""
            SELECT {ViewColumns}
              FROM geek_publishing.social_accounts
             WHERE workspace_id = @workspaceId
             ORDER BY platform, display_name, id;
            """, new { workspaceId }, cancellationToken: ct));
        return Result<IReadOnlyList<SocialAccount>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<SocialAccount>> ConnectAsync(Guid workspaceId, ConnectSocialAccountCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<SocialAccount>("A workspace is required.");
        if (ConnectProblem(command) is { } problem) return Invalid<SocialAccount>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<ViewRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.social_accounts
                (workspace_id, platform, platform_account_id, display_name, access_token, refresh_token, access_expires_at, refresh_expires_at, token_key_version, platform_user_id)
            VALUES
                (@workspaceId, @Platform, @PlatformAccountId, @DisplayName, @AccessToken, @RefreshToken, @AccessExpiresAt, @RefreshExpiresAt, @TokenKeyVersion, @PlatformUserId)
            ON CONFLICT (platform, platform_account_id) DO UPDATE
               SET display_name = EXCLUDED.display_name,
                   access_token = EXCLUDED.access_token,
                   refresh_token = EXCLUDED.refresh_token,
                   access_expires_at = EXCLUDED.access_expires_at,
                   refresh_expires_at = EXCLUDED.refresh_expires_at,
                   token_key_version = COALESCE(EXCLUDED.token_key_version, social_accounts.token_key_version),
                   platform_user_id = COALESCE(EXCLUDED.platform_user_id, social_accounts.platform_user_id),
                   status = 'connected',
                   status_reason = NULL,
                   connected_at = now()
             WHERE social_accounts.workspace_id = EXCLUDED.workspace_id
            RETURNING {ViewColumns};
            """,
            new
            {
                workspaceId,
                command.Platform,
                PlatformAccountId = command.PlatformAccountId.Trim(),
                DisplayName = command.DisplayName.Trim(),
                command.AccessToken,
                command.RefreshToken,
                AccessExpiresAt = command.AccessExpiresAt?.ToUniversalTime(),
                RefreshExpiresAt = command.RefreshExpiresAt?.ToUniversalTime(),
                TokenKeyVersion = CleanOptional(command.TokenKeyVersion),
                PlatformUserId = CleanOptional(command.PlatformUserId),
            },
            cancellationToken: ct));
        return row is null
            ? Conflict<SocialAccount>("That account is connected to another workspace. Disconnect it there first.")
            : Result<SocialAccount>.Success(row.ToModel());
    }

    public async Task<Result<SocialAccount>> ConnectDemoAsync(Guid workspaceId, ConnectDemoAccountCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<SocialAccount>("A workspace is required.");
        if (DemoProblem(command) is { } problem) return Invalid<SocialAccount>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<ViewRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.social_accounts (workspace_id, platform, platform_account_id, display_name, demo)
            SELECT w.id, @Platform, @PlatformAccountId, @DisplayName, true
              FROM geek_workspaces.workspaces w
             WHERE w.id = @workspaceId
               AND w.demo
            RETURNING {ViewColumns};
            """,
            new { workspaceId, command.Platform, PlatformAccountId = $"demo-{Guid.NewGuid()}", DisplayName = command.DisplayName.Trim() },
            cancellationToken: ct));
        if (row is not null) return Result<SocialAccount>.Success(row.ToModel());

        // GeekAPI refuses this before asking; this is the store's own guard, so a demo connection can never land in a real workspace.
        logger.LogWarning("A demo connection was refused: workspace {WorkspaceId} is not the demo account's.", workspaceId);
        return Conflict<SocialAccount>("Only the demo account's workspace takes demo connections.");
    }

    public async Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || accountId == Guid.Empty) return Invalid<DisconnectedSocialAccount>("A workspace and an account are required.");

        const string Sending = "A post is being sent through this account. Disconnect it when the send has finished.";
        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            var found = await conn.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                SELECT id FROM geek_publishing.social_accounts WHERE id = @accountId AND workspace_id = @workspaceId FOR UPDATE;
                """, new { workspaceId, accountId }, tx, cancellationToken: ct));
            if (found is null) return NotFound<DisconnectedSocialAccount>("No connected account has that id.");

            var sending = await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT 1 FROM geek_publishing.posts
                                WHERE workspace_id = @workspaceId AND account_id = @accountId AND status = 'publishing');
                """, new { workspaceId, accountId }, tx, cancellationToken: ct));
            if (sending) return Conflict<DisconnectedSocialAccount>(Sending);

            // A scheduled post cannot be sent without its account, so it goes with it; its draft stays.
            var removed = (await conn.QueryAsync<(Guid Id, Guid? MediaId)>(new CommandDefinition("""
                DELETE FROM geek_publishing.posts
                 WHERE workspace_id = @workspaceId
                   AND account_id = @accountId
                   AND status = 'scheduled'
                RETURNING id, media_id;
                """, new { workspaceId, accountId }, tx, cancellationToken: ct))).ToList();

            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM geek_publishing.social_accounts WHERE id = @accountId AND workspace_id = @workspaceId;",
                new { workspaceId, accountId }, tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
            return Result<DisconnectedSocialAccount>.Success(new DisconnectedSocialAccount(
                accountId, removed.Select(r => r.Id).ToList(), removed.Select(r => r.MediaId).OfType<Guid>().Distinct().ToList()));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && ex.ConstraintName == "ck_posts_under_way_account")
        {
            // A send was claimed between the check above and the delete; the database refused to leave it without its account.
            logger.LogWarning("A disconnect met a post claimed for sending a moment earlier; nothing was written.");
            return Conflict<DisconnectedSocialAccount>(Sending);
        }
    }

    public async Task<Result<SocialAccountTokens>> GetTokensAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || accountId == Guid.Empty) return Invalid<SocialAccountTokens>("A workspace and an account are required.");

        await using var conn = await OpenAsync(db, ct);
        var tokens = await ReadTokensAsync(conn, null, workspaceId, accountId, ct);
        return tokens is null ? NotFound<SocialAccountTokens>("No connected account has that id.") : Result<SocialAccountTokens>.Success(tokens);
    }

    public async Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default)
    {
        if (accountId == Guid.Empty) return Invalid<SocialAccountTokens>("An account is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<TokenRow>(new CommandDefinition(
            $"SELECT {TokenColumns} FROM geek_publishing.social_accounts WHERE id = @accountId;",
            new { accountId }, cancellationToken: ct));
        return row is null ? NotFound<SocialAccountTokens>("No connected account has that id.") : Result<SocialAccountTokens>.Success(row.ToModel());
    }

    public async Task<Result<SocialAccountTokens>> RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct = default)
    {
        if (accountId == Guid.Empty) return Invalid<SocialAccountTokens>("An account is required.");
        if (command is null) return Invalid<SocialAccountTokens>("The renewed tokens are required.");
        if (command.ReadAt == default) return Invalid<SocialAccountTokens>("When the tokens were read is required.");
        if (Blank(command.AccessToken)) return Invalid<SocialAccountTokens>("An access token is required.");
        if (command.RefreshToken is not null && Blank(command.RefreshToken)) return Invalid<SocialAccountTokens>("A refresh token, when given, is not blank.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<TokenRow>(new CommandDefinition($"""
            UPDATE geek_publishing.social_accounts
               SET access_token = @AccessToken,
                   access_expires_at = @AccessExpiresAt,
                   refresh_token = COALESCE(@RefreshToken, refresh_token),
                   refresh_expires_at = CASE WHEN @RefreshToken::text IS NULL THEN refresh_expires_at ELSE @RefreshExpiresAt END,
                   token_key_version = COALESCE(@TokenKeyVersion, token_key_version)
             WHERE id = @accountId
               AND status = 'connected'
               AND updated_at = @ReadAt
            RETURNING {TokenColumns};
            """,
            new
            {
                accountId,
                command.AccessToken,
                command.RefreshToken,
                AccessExpiresAt = command.AccessExpiresAt?.ToUniversalTime(),
                RefreshExpiresAt = command.RefreshExpiresAt?.ToUniversalTime(),
                ReadAt = command.ReadAt.ToUniversalTime(),
                TokenKeyVersion = CleanOptional(command.TokenKeyVersion),
            },
            cancellationToken: ct));
        if (row is not null) return Result<SocialAccountTokens>.Success(row.ToModel());

        var current = await conn.QuerySingleOrDefaultAsync<TokenRow>(new CommandDefinition(
            $"SELECT {TokenColumns} FROM geek_publishing.social_accounts WHERE id = @accountId;", new { accountId }, cancellationToken: ct));
        if (current is null) return NotFound<SocialAccountTokens>("No connected account has that id.");
        return current.Status != SocialAccountStatuses.Connected
            ? Conflict<SocialAccountTokens>("The account must be connected again. Nothing was written.")
            : Conflict<SocialAccountTokens>("The account's tokens changed since they were read. Nothing was written.");
    }

    public async Task<Result<SocialAccount>> MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct = default)
    {
        if (accountId == Guid.Empty) return Invalid<SocialAccount>("An account is required.");
        if (command is null || Blank(command.Reason)) return Invalid<SocialAccount>("Why the account must be connected again is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<ViewRow>(new CommandDefinition($"""
            UPDATE geek_publishing.social_accounts
               SET status = 'needs_reconnect',
                   status_reason = @Reason
             WHERE id = @accountId
            RETURNING {ViewColumns};
            """, new { accountId, Reason = command.Reason.Trim() }, cancellationToken: ct));
        return row is null ? NotFound<SocialAccount>("No connected account has that id.") : Result<SocialAccount>.Success(row.ToModel());
    }

    public async Task<Result<RemovedPublishingAccounts>> RemoveByPlatformUserAsync(
        RemovePublishingAccountsByPlatformUserCommand command, CancellationToken ct = default)
    {
        if (command is null) return Invalid<RemovedPublishingAccounts>("A removal request is required.");
        if (command.Platforms is null || command.Platforms.Count == 0)
            return Invalid<RemovedPublishingAccounts>("At least one platform is required.");
        foreach (var platform in command.Platforms)
        {
            if (!SocialAccountPlatforms.All.Contains(platform))
                return Invalid<RemovedPublishingAccounts>($"A platform is one of {string.Join(", ", SocialAccountPlatforms.All)}.");
        }

        if (Blank(command.PlatformUserId) || command.PlatformUserId.Trim().Length > 255 || HasControl(command.PlatformUserId))
            return Invalid<RemovedPublishingAccounts>("A valid platform user id is required.");

        var platforms = command.Platforms.Distinct(StringComparer.Ordinal).ToArray();
        var userId = command.PlatformUserId.Trim();

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var targets = (await conn.QueryAsync<Guid>(new CommandDefinition("""
            SELECT id
              FROM geek_publishing.social_accounts
             WHERE platform = ANY(@platforms)
               AND platform_user_id = @userId
               AND NOT demo
               FOR UPDATE;
            """, new { platforms, userId }, tx, cancellationToken: ct))).ToArray();

        if (targets.Length == 0)
        {
            await tx.CommitAsync(ct);
            return Result<RemovedPublishingAccounts>.Success(new RemovedPublishingAccounts(0, [], []));
        }

        // Delete scheduled posts for these accounts (their drafts stay), and fail any in-flight publishing posts
        // so ck_posts_under_way_account allows removing the revoked account rows immediately.
        var removedPosts = (await conn.QueryAsync<(Guid Id, Guid? MediaId)>(new CommandDefinition("""
            DELETE FROM geek_publishing.posts
             WHERE account_id = ANY(@targets)
               AND status = 'scheduled'
            RETURNING id, media_id;
            """, new { targets }, tx, cancellationToken: ct))).ToList();

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.posts
               SET status = 'failed',
                   error_message = 'The connected account was removed after the platform revoked access.',
                   failure_kind = 'other',
                   claim_id = NULL,
                   claimed_until = NULL,
                   account_id = NULL
             WHERE account_id = ANY(@targets)
               AND status = 'publishing';
            """, new { targets }, tx, cancellationToken: ct));

        var deleted = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_publishing.social_accounts
             WHERE id = ANY(@targets);
            """, new { targets }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<RemovedPublishingAccounts>.Success(new RemovedPublishingAccounts(
            deleted,
            removedPosts.Select(r => r.Id).ToList(),
            removedPosts.Select(r => r.MediaId).OfType<Guid>().Distinct().ToList()));
    }

    /// <summary>One workspace's account with its tokens, inside the caller's transaction when it has one.</summary>
    internal static async Task<SocialAccountTokens?> ReadTokensAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid workspaceId, Guid accountId, CancellationToken ct)
    {
        var row = await conn.QuerySingleOrDefaultAsync<TokenRow>(new CommandDefinition(
            $"SELECT {TokenColumns} FROM geek_publishing.social_accounts WHERE id = @accountId AND workspace_id = @workspaceId;",
            new { workspaceId, accountId }, tx, cancellationToken: ct));
        return row?.ToModel();
    }

    /// <summary>A connect as GeekAPI sends it, checked here before the database's own checks see it.</summary>
    internal static string? ConnectProblem(ConnectSocialAccountCommand? command)
    {
        if (command is null) return "An account is required.";
        if (!SocialAccountPlatforms.All.Contains(command.Platform)) return $"A platform is one of {string.Join(", ", SocialAccountPlatforms.All)}.";
        if (PostSendingRepository.PlatformIdProblem(command.PlatformAccountId, "The platform's id for the account") is { } idProblem) return idProblem;
        if (NameProblem(command.DisplayName) is { } nameProblem) return nameProblem;
        if (Blank(command.AccessToken)) return "An access token is required.";
        if (command.RefreshToken is not null && Blank(command.RefreshToken)) return "A refresh token, when given, is not blank.";
        if (command.RefreshExpiresAt is not null && command.RefreshToken is null) return "A refresh token's expiry comes with the refresh token.";
        if (command.TokenKeyVersion is not null && (Blank(command.TokenKeyVersion) || command.TokenKeyVersion.Trim().Length > 32 || HasControl(command.TokenKeyVersion)))
            return "A token key version, when given, is 1 to 32 plain characters.";
        if (command.PlatformUserId is not null && (Blank(command.PlatformUserId) || command.PlatformUserId.Trim().Length > 255 || HasControl(command.PlatformUserId)))
            return "A platform user id, when given, is 1 to 255 plain characters.";
        return null;
    }

    private static string? CleanOptional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A demo connection as GeekAPI sends it, checked here before the database's own checks see it.</summary>
    internal static string? DemoProblem(ConnectDemoAccountCommand? command)
    {
        if (command is null) return "A demo connection is required.";
        if (!SocialAccountPlatforms.All.Contains(command.Platform)) return $"A platform is one of {string.Join(", ", SocialAccountPlatforms.All)}.";
        return NameProblem(command.DisplayName);
    }

    /// <summary>An account's name: 1 to 255 characters once trimmed, with no control characters.</summary>
    internal static string? NameProblem(string? displayName)
    {
        if (Blank(displayName)) return "An account's name is required.";
        if (displayName!.Trim().Length > 255) return "An account's name is at most 255 characters.";
        if (HasControl(displayName)) return "An account's name cannot hold control characters.";
        return null;
    }

    private sealed class ViewRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string Platform { get; init; } = "";
        public string PlatformAccountId { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public bool Demo { get; init; }
        public bool CanRenew { get; init; }
        public DateTime? AccessExpiresAt { get; init; }
        public DateTime? RefreshExpiresAt { get; init; }
        public string Status { get; init; } = "";
        public string? StatusReason { get; init; }
        public DateTime ConnectedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public SocialAccount ToModel() => new(
            Id, WorkspaceId, Platform, PlatformAccountId, DisplayName, Demo, CanRenew, Utc(AccessExpiresAt), Utc(RefreshExpiresAt), Status,
            StatusReason, Utc(ConnectedAt), Utc(UpdatedAt));
    }

    private sealed class TokenRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string Platform { get; init; } = "";
        public string PlatformAccountId { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public bool Demo { get; init; }
        public string? AccessToken { get; init; }
        public string? RefreshToken { get; init; }
        public DateTime? AccessExpiresAt { get; init; }
        public DateTime? RefreshExpiresAt { get; init; }
        public string Status { get; init; } = "";
        public string? StatusReason { get; init; }
        public DateTime ConnectedAt { get; init; }
        public DateTime UpdatedAt { get; init; }
        public string? TokenKeyVersion { get; init; }
        public string? PlatformUserId { get; init; }

        public SocialAccountTokens ToModel() => new(
            Id, WorkspaceId, Platform, PlatformAccountId, DisplayName, Demo, AccessToken, RefreshToken, Utc(AccessExpiresAt),
            Utc(RefreshExpiresAt), Status, StatusReason, Utc(ConnectedAt), Utc(UpdatedAt), TokenKeyVersion, PlatformUserId);
    }
}
