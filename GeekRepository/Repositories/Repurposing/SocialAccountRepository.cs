using Dapper;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Repurposing.RepurposingDb;

namespace GeekRepository.Repositories.Repurposing;

/// <summary>
/// geek_repurposing.social_accounts over Dapper (plan, Step 6). The tokens are ciphertext GeekAPI wrote; this store keeps them and
/// hands them back only to GeekAPI's calls that send or revoke, never in a list. One platform account belongs to one tenant: a
/// connect by a second tenant is refused, and a tenant connecting its own account again replaces its tokens and clears its problem.
/// </summary>
public sealed class SocialAccountRepository(IDbConnectionFactory db, ILogger<SocialAccountRepository> logger) : ISocialAccountStore
{
    private const string ViewColumns = """
        id AS Id,
        tenant_id AS TenantId,
        platform AS Platform,
        platform_account_id AS PlatformAccountId,
        display_name AS DisplayName,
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
        tenant_id AS TenantId,
        platform AS Platform,
        platform_account_id AS PlatformAccountId,
        display_name AS DisplayName,
        access_token AS AccessToken,
        refresh_token AS RefreshToken,
        access_expires_at AS AccessExpiresAt,
        refresh_expires_at AS RefreshExpiresAt,
        status AS Status,
        status_reason AS StatusReason,
        connected_at AS ConnectedAt,
        updated_at AS UpdatedAt
        """;

    public async Task<Result<IReadOnlyList<SocialAccount>>> ListAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Invalid<IReadOnlyList<SocialAccount>>("A tenant is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<ViewRow>(new CommandDefinition($"""
            SELECT {ViewColumns}
              FROM geek_repurposing.social_accounts
             WHERE tenant_id = @tenantId
             ORDER BY platform, display_name, id;
            """, new { tenantId }, cancellationToken: ct));
        return Result<IReadOnlyList<SocialAccount>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<SocialAccount>> ConnectAsync(Guid tenantId, ConnectSocialAccountCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Invalid<SocialAccount>("A tenant is required.");
        if (ConnectProblem(command) is { } problem) return Invalid<SocialAccount>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<ViewRow>(new CommandDefinition($"""
            INSERT INTO geek_repurposing.social_accounts
                (tenant_id, platform, platform_account_id, display_name, access_token, refresh_token, access_expires_at, refresh_expires_at)
            VALUES
                (@tenantId, @Platform, @PlatformAccountId, @DisplayName, @AccessToken, @RefreshToken, @AccessExpiresAt, @RefreshExpiresAt)
            ON CONFLICT (platform, platform_account_id) DO UPDATE
               SET display_name = EXCLUDED.display_name,
                   access_token = EXCLUDED.access_token,
                   refresh_token = EXCLUDED.refresh_token,
                   access_expires_at = EXCLUDED.access_expires_at,
                   refresh_expires_at = EXCLUDED.refresh_expires_at,
                   status = 'connected',
                   status_reason = NULL,
                   connected_at = now()
             WHERE social_accounts.tenant_id = EXCLUDED.tenant_id
            RETURNING {ViewColumns};
            """,
            new
            {
                tenantId,
                command.Platform,
                PlatformAccountId = command.PlatformAccountId.Trim(),
                DisplayName = command.DisplayName.Trim(),
                command.AccessToken,
                command.RefreshToken,
                AccessExpiresAt = command.AccessExpiresAt?.ToUniversalTime(),
                RefreshExpiresAt = command.RefreshExpiresAt?.ToUniversalTime(),
            },
            cancellationToken: ct));
        return row is null
            ? Conflict<SocialAccount>("That account is connected to another workspace. Disconnect it there first.")
            : Result<SocialAccount>.Success(row.ToModel());
    }

    public async Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid tenantId, Guid accountId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || accountId == Guid.Empty) return Invalid<DisconnectedSocialAccount>("A tenant and an account are required.");

        const string Sending = "A post is being sent through this account. Disconnect it when the send has finished.";
        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            var found = await conn.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
                SELECT id FROM geek_repurposing.social_accounts WHERE id = @accountId AND tenant_id = @tenantId FOR UPDATE;
                """, new { tenantId, accountId }, tx, cancellationToken: ct));
            if (found is null) return NotFound<DisconnectedSocialAccount>("No connected account has that id.");

            var sending = await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT 1 FROM geek_repurposing.held_posts
                                WHERE tenant_id = @tenantId AND account_id = @accountId AND status = 'publishing');
                """, new { tenantId, accountId }, tx, cancellationToken: ct));
            if (sending) return Conflict<DisconnectedSocialAccount>(Sending);

            var unscheduled = (await conn.QueryAsync<Guid>(new CommandDefinition("""
                UPDATE geek_repurposing.held_posts
                   SET status = 'draft',
                       account_id = NULL,
                       scheduled_for = NULL,
                       platform_media_id = NULL,
                       prepared_at = NULL,
                       youtube_privacy = NULL,
                       youtube_made_for_kids = NULL,
                       youtube_altered_content = NULL
                 WHERE tenant_id = @tenantId
                   AND account_id = @accountId
                   AND status = 'scheduled'
                RETURNING id;
                """, new { tenantId, accountId }, tx, cancellationToken: ct))).ToList();

            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM geek_repurposing.social_accounts WHERE id = @accountId AND tenant_id = @tenantId;",
                new { tenantId, accountId }, tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
            return Result<DisconnectedSocialAccount>.Success(new DisconnectedSocialAccount(accountId, unscheduled));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && ex.ConstraintName == "ck_held_posts_publishing_account")
        {
            // A send was claimed between the check above and the delete; the database refused to leave it without its account.
            logger.LogWarning("A disconnect met a post claimed for sending a moment earlier; nothing was written.");
            return Conflict<DisconnectedSocialAccount>(Sending);
        }
    }

    public async Task<Result<SocialAccountTokens>> GetTokensAsync(Guid tenantId, Guid accountId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || accountId == Guid.Empty) return Invalid<SocialAccountTokens>("A tenant and an account are required.");

        await using var conn = await OpenAsync(db, ct);
        var tokens = await ReadTokensAsync(conn, null, tenantId, accountId, ct);
        return tokens is null ? NotFound<SocialAccountTokens>("No connected account has that id.") : Result<SocialAccountTokens>.Success(tokens);
    }

    public async Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default)
    {
        if (accountId == Guid.Empty) return Invalid<SocialAccountTokens>("An account is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<TokenRow>(new CommandDefinition(
            $"SELECT {TokenColumns} FROM geek_repurposing.social_accounts WHERE id = @accountId;",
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
            UPDATE geek_repurposing.social_accounts
               SET access_token = @AccessToken,
                   access_expires_at = @AccessExpiresAt,
                   refresh_token = COALESCE(@RefreshToken, refresh_token),
                   refresh_expires_at = CASE WHEN @RefreshToken::text IS NULL THEN refresh_expires_at ELSE @RefreshExpiresAt END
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
            },
            cancellationToken: ct));
        if (row is not null) return Result<SocialAccountTokens>.Success(row.ToModel());

        var current = await conn.QuerySingleOrDefaultAsync<TokenRow>(new CommandDefinition(
            $"SELECT {TokenColumns} FROM geek_repurposing.social_accounts WHERE id = @accountId;", new { accountId }, cancellationToken: ct));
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
            UPDATE geek_repurposing.social_accounts
               SET status = 'needs_reconnect',
                   status_reason = @Reason
             WHERE id = @accountId
            RETURNING {ViewColumns};
            """, new { accountId, Reason = command.Reason.Trim() }, cancellationToken: ct));
        return row is null ? NotFound<SocialAccount>("No connected account has that id.") : Result<SocialAccount>.Success(row.ToModel());
    }

    /// <summary>One tenant's account with its tokens, inside the caller's transaction when it has one.</summary>
    internal static async Task<SocialAccountTokens?> ReadTokensAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid tenantId, Guid accountId, CancellationToken ct)
    {
        var row = await conn.QuerySingleOrDefaultAsync<TokenRow>(new CommandDefinition(
            $"SELECT {TokenColumns} FROM geek_repurposing.social_accounts WHERE id = @accountId AND tenant_id = @tenantId;",
            new { tenantId, accountId }, tx, cancellationToken: ct));
        return row?.ToModel();
    }

    /// <summary>A connect as GeekAPI sends it, checked here before the database's own checks see it.</summary>
    internal static string? ConnectProblem(ConnectSocialAccountCommand? command)
    {
        if (command is null) return "An account is required.";
        if (!SocialAccountPlatforms.All.Contains(command.Platform)) return $"A platform is one of {string.Join(", ", SocialAccountPlatforms.All)}.";
        if (HeldPostSendingRepository.PlatformIdProblem(command.PlatformAccountId, "The platform's id for the account") is { } idProblem) return idProblem;
        if (Blank(command.DisplayName)) return "An account's name is required.";
        if (command.DisplayName.Trim().Length > 255) return "An account's name is at most 255 characters.";
        if (HasControl(command.DisplayName)) return "An account's name cannot hold control characters.";
        if (Blank(command.AccessToken)) return "An access token is required.";
        if (command.RefreshToken is not null && Blank(command.RefreshToken)) return "A refresh token, when given, is not blank.";
        if (command.RefreshExpiresAt is not null && command.RefreshToken is null) return "A refresh token's expiry comes with the refresh token.";
        return null;
    }

    private sealed class ViewRow
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public string Platform { get; init; } = "";
        public string PlatformAccountId { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public bool CanRenew { get; init; }
        public DateTime? AccessExpiresAt { get; init; }
        public DateTime? RefreshExpiresAt { get; init; }
        public string Status { get; init; } = "";
        public string? StatusReason { get; init; }
        public DateTime ConnectedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public SocialAccount ToModel() => new(
            Id, TenantId, Platform, PlatformAccountId, DisplayName, CanRenew, Utc(AccessExpiresAt), Utc(RefreshExpiresAt), Status, StatusReason,
            Utc(ConnectedAt), Utc(UpdatedAt));
    }

    private sealed class TokenRow
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public string Platform { get; init; } = "";
        public string PlatformAccountId { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string AccessToken { get; init; } = "";
        public string? RefreshToken { get; init; }
        public DateTime? AccessExpiresAt { get; init; }
        public DateTime? RefreshExpiresAt { get; init; }
        public string Status { get; init; } = "";
        public string? StatusReason { get; init; }
        public DateTime ConnectedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public SocialAccountTokens ToModel() => new(
            Id, TenantId, Platform, PlatformAccountId, DisplayName, AccessToken, RefreshToken, Utc(AccessExpiresAt), Utc(RefreshExpiresAt),
            Status, StatusReason, Utc(ConnectedAt), Utc(UpdatedAt));
    }
}
