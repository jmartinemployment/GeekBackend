using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Social;
using GeekRepository.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GeekRepository.Repositories.Social;

/// <summary>
/// geek_social in GeekRepository's own Postgres. Writes go through <see cref="SocialDbContext"/>;
/// reads are Dapper queries that name each column. Every method answers a Result and nothing throws
/// past its boundary: a database failure is a failed Result with a <see cref="SocialFailureCodes"/>
/// value, logged by operation and never with a row's content.
/// </summary>
/// <remarks>
/// The rules the database enforces, so two callers cannot break them by racing: a draft's state
/// moves only from the state the caller read (a compare-and-set update), a comment holds at most one
/// answer (a partial unique index), an event is stored once however often it is delivered (a unique
/// key and ON CONFLICT DO NOTHING), and a draft cannot begin sending from an account whose kill
/// switch is on or that needs reconnecting. A comment's text and a commenter's name are never read
/// back past their retention deadline, whether or not the purge has run.
/// </remarks>
public sealed class SocialRepository : ISocialStore, ISocialAccountRemover
{
    public const int DefaultListLimit = 50;
    public const int MaxListLimit = 200;

    private const string AccountColumns = """
        id AS Id,
        tenant_id AS TenantId,
        platform AS Platform,
        platform_account_id AS PlatformAccountId,
        display_name AS DisplayName,
        status AS Status,
        sends_disabled AS SendsDisabled,
        token_expires_at AS TokenExpiresAt,
        connected_at AS ConnectedAt
        """;

    private const string BusinessConnectionColumns = """
        id AS Id,
        tenant_id AS TenantId,
        platform AS Platform,
        business_id AS BusinessId,
        status AS Status,
        token_expires_at AS TokenExpiresAt,
        connected_at AS ConnectedAt
        """;

    private const string BusinessAssetColumns = """
        id AS Id,
        tenant_id AS TenantId,
        business_connection_id AS BusinessConnectionId,
        kind AS Kind,
        platform_asset_id AS PlatformAssetId,
        display_name AS DisplayName,
        relation AS Relation,
        listed_at AS ListedAt
        """;

    private const string PostColumns = """
        id AS Id,
        account_id AS AccountId,
        platform AS Platform,
        platform_post_id AS PlatformPostId,
        kind AS Kind,
        text AS Text,
        link_url AS LinkUrl,
        image_url AS ImageUrl,
        scheduled_for AS ScheduledFor,
        published_at AS PublishedAt,
        created_at AS CreatedAt
        """;

    private const string HeldPostColumns = """
        id AS Id,
        tenant_id AS TenantId,
        actor_user_id AS ActorUserId,
        text AS Text,
        image_url AS ImageUrl,
        video_url AS VideoUrl,
        link_url AS LinkUrl,
        link_title AS LinkTitle,
        link_description AS LinkDescription,
        approved_link AS ApprovedLink,
        publish_at AS PublishAt,
        status AS Status,
        claimed_at AS ClaimedAt,
        created_at AS CreatedAt,
        finished_at AS FinishedAt
        """;

    private const string HeldTargetColumns = """
        id AS Id,
        held_post_id AS HeldPostId,
        account_id AS AccountId,
        platform AS Platform,
        kind AS Kind,
        status AS Status,
        platform_post_id AS PlatformPostId,
        failure_code AS FailureCode,
        failure_text AS FailureText,
        attempted_at AS AttemptedAt
        """;

    // The text and the author's name come back only while their deadline is ahead.
    private const string EventSelect = """
        SELECT e.id AS Id,
               e.tenant_id AS TenantId,
               e.account_id AS AccountId,
               e.platform AS Platform,
               e.platform_event_id AS PlatformEventId,
               a.platform_account_id AS PlatformAccountId,
               e.kind AS Kind,
               e.platform_post_id AS PlatformPostId,
               e.platform_comment_id AS PlatformCommentId,
               e.parent_platform_comment_id AS ParentPlatformCommentId,
               e.author_platform_id AS AuthorPlatformId,
               CASE WHEN e.author_expires_at IS NULL OR e.author_expires_at > @now THEN e.author_display_name END AS AuthorDisplayName,
               CASE WHEN e.text_expires_at IS NULL OR e.text_expires_at > @now THEN e.text END AS Text,
               e.reaction_type AS ReactionType,
               e.occurred_at AS OccurredAt,
               e.received_at AS ReceivedAt,
               e.text_expires_at AS TextExpiresAt,
               e.author_expires_at AS AuthorExpiresAt,
               e.triage_outcome AS TriageOutcome,
               e.triage_failure_code AS TriageFailureCode,
               e.triaged_at AS TriagedAt
        FROM geek_social.engagement_events e
        INNER JOIN geek_social.social_accounts a ON a.id = e.account_id
        """;

    private const string DraftColumns = """
        id AS Id,
        tenant_id AS TenantId,
        account_id AS AccountId,
        engagement_event_id AS EngagementEventId,
        platform AS Platform,
        category AS Category,
        draft_text AS DraftText,
        needs_human_reason AS NeedsHumanReason,
        review_refusal AS ReviewRefusal,
        status AS Status,
        sent_platform_comment_id AS SentPlatformCommentId,
        failure_code AS FailureCode,
        created_at AS CreatedAt,
        decided_at AS DecidedAt,
        sending_started_at AS SendingStartedAt
        """;

    private const string AuditColumns = """
        id AS Id,
        account_id AS AccountId,
        platform AS Platform,
        action AS Action,
        outcome AS Outcome,
        platform_object_id AS PlatformObjectId,
        reply_draft_id AS ReplyDraftId,
        failure_code AS FailureCode,
        failure_detail AS FailureDetail,
        actor_user_id AS ActorUserId,
        occurred_at AS OccurredAt
        """;

    private const string FailureColumns = """
        id AS Id,
        tenant_id AS TenantId,
        step AS Step,
        code AS Code,
        occurred_at AS OccurredAt
        """;

    private static readonly Regex FailureCode = new("^[a-z_]{1,64}$", RegexOptions.CultureInvariant);

    private readonly SocialDbContext _db;
    private readonly IDbConnectionFactory _connections;
    private readonly TimeProvider _time;
    private readonly ILogger<SocialRepository> _logger;

    public SocialRepository(
        SocialDbContext db,
        IDbConnectionFactory connections,
        TimeProvider time,
        ILogger<SocialRepository> logger)
    {
        _db = db;
        _connections = connections;
        _time = time;
        _logger = logger;
    }

    // ----- Tenants -----

    public Task<Result<SocialTenant>> GetTenantByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        GuardAsync("get a tenant", async () =>
        {
            if (ownerUserId == Guid.Empty) return Invalid<SocialTenant>("ownerUserId is required.");
            var row = await _db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.OwnerUserId == ownerUserId, ct).ConfigureAwait(false);
            return row is null ? NotFound<SocialTenant>("No tenant for this person.") : Result<SocialTenant>.Success(ToTenant(row));
        }, ct);

    public Task<Result<SocialTenant>> GetTenantAsync(Guid tenantId, CancellationToken ct = default) =>
        GuardAsync("get a tenant by id", async () =>
        {
            if (tenantId == Guid.Empty) return Invalid<SocialTenant>("tenantId is required.");
            var row = await _db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId, ct).ConfigureAwait(false);
            return row is null ? NotFound<SocialTenant>("No such tenant.") : Result<SocialTenant>.Success(ToTenant(row));
        }, ct);

    public Task<Result<SocialTenant>> CreateTenantAsync(CreateSocialTenantCommand command, CancellationToken ct = default) =>
        GuardAsync("create a tenant", async () =>
        {
            if (command is null) return Invalid<SocialTenant>("A tenant is required.");
            if (command.OwnerUserId == Guid.Empty) return Invalid<SocialTenant>("ownerUserId is required.");
            if (string.IsNullOrWhiteSpace(command.Name)) return Invalid<SocialTenant>("name is required.");

            var row = new SocialTenantRow
            {
                Id = Guid.NewGuid(),
                OwnerUserId = command.OwnerUserId,
                Name = command.Name.Trim(),
                CreatedAt = SocialTime.Normalize(Now()),
            };
            _db.Tenants.Add(row);
            // The unique index on the owner makes a second sign-up of the same person a conflict, not a second tenant.
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<SocialTenant>.Success(ToTenant(row));
        }, ct);

    public Task<Result<SocialTenant>> AcceptAiTermsAsync(Guid tenantId, DateTime at, CancellationToken ct = default) =>
        GuardAsync("accept the AI terms", async () =>
        {
            if (at == default) return Invalid<SocialTenant>("at is required.");
            DateTime? accepted = SocialTime.Normalize(at);

            // The first acceptance stands; a repeat changes nothing, so the recorded time is when they first agreed.
            await _db.Tenants
                .Where(t => t.Id == tenantId && t.AiConsentAcceptedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.AiConsentAcceptedAt, accepted), ct).ConfigureAwait(false);

            var row = await _db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId, ct).ConfigureAwait(false);
            return row is null ? NotFound<SocialTenant>("No such tenant.") : Result<SocialTenant>.Success(ToTenant(row));
        }, ct);

    // ----- Accounts -----

    public Task<Result<SocialAccount>> ConnectAccountAsync(Guid tenantId, ConnectSocialAccountCommand command, CancellationToken ct = default) =>
        GuardAsync("connect an account", async () =>
        {
            if (command is null) return Invalid<SocialAccount>("An account is required.");
            if (!SocialPlatforms.IsKnown(command.Platform)) return Invalid<SocialAccount>($"Unknown platform '{command.Platform}'.");
            if (string.IsNullOrWhiteSpace(command.PlatformAccountId)) return Invalid<SocialAccount>("platformAccountId is required.");
            if (string.IsNullOrWhiteSpace(command.DisplayName)) return Invalid<SocialAccount>("displayName is required.");
            if (TokenProblem(command.Token) is { } tokenProblem) return Invalid<SocialAccount>(tokenProblem);

            var row = await _db.Accounts
                .FirstOrDefaultAsync(a => a.Platform == command.Platform && a.PlatformAccountId == command.PlatformAccountId, ct)
                .ConfigureAwait(false);

            // One account belongs to one tenant. Another tenant's account is never taken over and never named.
            if (row is not null && row.TenantId != tenantId)
                return Conflict<SocialAccount>("That account is already connected to another customer.");

            if (row is null)
            {
                row = new SocialAccountRow
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    Platform = command.Platform,
                    PlatformAccountId = command.PlatformAccountId.Trim(),
                };
                _db.Accounts.Add(row);
            }
            else
            {
                row.Version++;
            }

            row.DisplayName = command.DisplayName.Trim();
            row.Status = SocialAccountStatuses.Connected;
            if (!string.IsNullOrWhiteSpace(command.PlatformUserId)) row.PlatformUserId = command.PlatformUserId.Trim();
            ApplyToken(row, command.Token);
            row.ConnectedAt = SocialTime.Normalize(command.ConnectedAt);

            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<SocialAccount>.Success(ToAccount(row));
        }, ct);

    public Task<Result<IReadOnlyList<SocialAccount>>> ListAccountsAsync(Guid tenantId, CancellationToken ct = default) =>
        GuardAsync("list accounts", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = await conn.QueryAsync<AccountReadRow>(new CommandDefinition(
                $"SELECT {AccountColumns} FROM geek_social.social_accounts WHERE tenant_id = @tenantId ORDER BY display_name, platform", new { tenantId }, cancellationToken: ct)).ConfigureAwait(false);
            return Result<IReadOnlyList<SocialAccount>>.Success(rows.Select(r => r.ToModel()).ToList());
        }, ct);

    public Task<Result<SocialAccount>> GetAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        GuardAsync("get an account", async () =>
        {
            var account = await ReadAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
            return account is null ? NotFound<SocialAccount>("No such account.") : Result<SocialAccount>.Success(account);
        }, ct);

    public Task<Result<SocialAccountCredential>> GetCredentialAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        GuardAsync("get a credential", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var row = await conn.QuerySingleOrDefaultAsync<CredentialReadRow>(new CommandDefinition(
                """
                SELECT id AS Id, token_cipher AS TokenCipher, token_iv AS TokenIv, token_tag AS TokenTag, token_expires_at AS TokenExpiresAt
                FROM geek_social.social_accounts WHERE id = @accountId AND tenant_id = @tenantId
                """, new { accountId, tenantId }, cancellationToken: ct)).ConfigureAwait(false);

            return row is null
                ? NotFound<SocialAccountCredential>("No such account.")
                : Result<SocialAccountCredential>.Success(new SocialAccountCredential
                {
                    AccountId = row.Id,
                    Token = new SocialEncryptedToken
                    {
                        Cipher = row.TokenCipher,
                        Iv = row.TokenIv,
                        Tag = row.TokenTag,
                        ExpiresAt = row.TokenExpiresAt,
                    },
                });
        }, ct);

    public Task<Result<SocialAccount>> StoreTokenAsync(Guid tenantId, Guid accountId, StoreSocialTokenCommand command, CancellationToken ct = default) =>
        GuardAsync("store a token", async () =>
        {
            if (command is null) return Invalid<SocialAccount>("A token is required.");
            if (TokenProblem(command.Token) is { } tokenProblem) return Invalid<SocialAccount>(tokenProblem);

            var row = await _db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId && a.TenantId == tenantId, ct).ConfigureAwait(false);
            if (row is null) return NotFound<SocialAccount>("No such account.");

            ApplyToken(row, command.Token);
            row.Status = SocialAccountStatuses.Connected;
            row.Version++;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<SocialAccount>.Success(ToAccount(row));
        }, ct);

    public Task<Result<SocialAccount>> MarkReconnectRequiredAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        GuardAsync("mark an account for reconnection", async () =>
        {
            var row = await _db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId && a.TenantId == tenantId, ct).ConfigureAwait(false);
            if (row is null) return NotFound<SocialAccount>("No such account.");

            row.Status = SocialAccountStatuses.ReconnectRequired;
            row.Version++;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<SocialAccount>.Success(ToAccount(row));
        }, ct);

    public Task<Result<SocialAccount>> UpdateSettingsAsync(Guid tenantId, Guid accountId, UpdateSocialAccountSettingsCommand command, CancellationToken ct = default) =>
        GuardAsync("update account settings", async () =>
        {
            if (command is null) return Invalid<SocialAccount>("Settings are required.");

            var row = await _db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId && a.TenantId == tenantId, ct).ConfigureAwait(false);
            if (row is null) return NotFound<SocialAccount>("No such account.");

            row.SendsDisabled = command.SendsDisabled;
            row.Version++;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<SocialAccount>.Success(ToAccount(row));
        }, ct);

    // ----- Business logins -----

    public Task<Result<BusinessConnection>> ConnectBusinessAsync(Guid tenantId, ConnectBusinessCommand command, CancellationToken ct = default) =>
        GuardAsync("connect a business", async () =>
        {
            if (command is null) return Invalid<BusinessConnection>("A business is required.");
            if (!SocialPlatforms.IsKnown(command.Platform)) return Invalid<BusinessConnection>($"Unknown platform '{command.Platform}'.");
            if (string.IsNullOrWhiteSpace(command.BusinessId)) return Invalid<BusinessConnection>("businessId is required.");
            if (TokenProblem(command.Token) is { } tokenProblem) return Invalid<BusinessConnection>(tokenProblem);

            var businessId = command.BusinessId.Trim();
            var row = await _db.BusinessConnections
                .FirstOrDefaultAsync(b => b.Platform == command.Platform && b.BusinessId == businessId, ct)
                .ConfigureAwait(false);

            // One business belongs to one tenant. Another tenant's business is never taken over and never named.
            if (row is not null && row.TenantId != tenantId)
                return Conflict<BusinessConnection>("That business is already connected to another customer.");

            if (row is null)
            {
                row = new BusinessConnectionRow
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    Platform = command.Platform,
                    BusinessId = businessId,
                };
                _db.BusinessConnections.Add(row);
            }
            else
            {
                row.Version++;
            }

            row.Status = SocialAccountStatuses.Connected;
            row.TokenCipher = command.Token.Cipher;
            row.TokenIv = command.Token.Iv;
            row.TokenTag = command.Token.Tag;
            row.TokenExpiresAt = command.Token.ExpiresAt is { } expires ? SocialTime.Normalize(expires) : null;
            row.ConnectedAt = SocialTime.Normalize(command.ConnectedAt);

            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<BusinessConnection>.Success(ToBusinessConnection(row));
        }, ct);

    public Task<Result<IReadOnlyList<BusinessAsset>>> ReplaceBusinessAssetsAsync(
        Guid tenantId, Guid businessConnectionId, ReplaceBusinessAssetsCommand command, CancellationToken ct = default) =>
        GuardAsync("replace a business's assets", async () =>
        {
            if (command is null) return Invalid<IReadOnlyList<BusinessAsset>>("Assets are required.");
            if (command.ListedAt == default) return Invalid<IReadOnlyList<BusinessAsset>>("listedAt is required.");

            // Every entry is checked before anything is deleted, so a bad list changes nothing. Nothing is
            // skipped or defaulted: an asset the platform listed without a name is refused, not renamed.
            var seen = new HashSet<(string Kind, string Id)>();
            foreach (var entry in command.Assets)
            {
                if (entry is null) return Invalid<IReadOnlyList<BusinessAsset>>("An asset entry is empty.");
                if (!BusinessAssetKinds.IsKnown(entry.Kind)) return Invalid<IReadOnlyList<BusinessAsset>>($"Unknown asset kind '{entry.Kind}'.");
                if (!BusinessAssetRelations.IsKnown(entry.Relation)) return Invalid<IReadOnlyList<BusinessAsset>>($"Unknown asset relation '{entry.Relation}'.");
                if (string.IsNullOrWhiteSpace(entry.PlatformAssetId)) return Invalid<IReadOnlyList<BusinessAsset>>("platformAssetId is required.");
                if (string.IsNullOrWhiteSpace(entry.DisplayName)) return Invalid<IReadOnlyList<BusinessAsset>>("displayName is required.");
                if (!seen.Add((entry.Kind, entry.PlatformAssetId.Trim())))
                    return Invalid<IReadOnlyList<BusinessAsset>>($"The {entry.Kind} '{entry.PlatformAssetId.Trim()}' is listed twice.");
            }

            var owned = await _db.BusinessConnections.AsNoTracking()
                .AnyAsync(b => b.Id == businessConnectionId && b.TenantId == tenantId, ct).ConfigureAwait(false);
            if (!owned) return NotFound<IReadOnlyList<BusinessAsset>>("No such business.");

            var listedAt = SocialTime.Normalize(command.ListedAt);
            await using var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await _db.BusinessAssets
                .Where(a => a.BusinessConnectionId == businessConnectionId && a.TenantId == tenantId)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);

            var rows = command.Assets.Select(entry => new BusinessAssetRow
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                BusinessConnectionId = businessConnectionId,
                Kind = entry.Kind,
                PlatformAssetId = entry.PlatformAssetId.Trim(),
                DisplayName = entry.DisplayName.Trim(),
                Relation = entry.Relation,
                ListedAt = listedAt,
            }).ToList();
            _db.BusinessAssets.AddRange(rows);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);

            return Result<IReadOnlyList<BusinessAsset>>.Success(rows.Select(ToBusinessAsset).ToList());
        }, ct);

    public Task<Result<IReadOnlyList<BusinessConnection>>> ListBusinessConnectionsAsync(Guid tenantId, CancellationToken ct = default) =>
        GuardAsync("list business connections", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = await conn.QueryAsync<BusinessConnection>(new CommandDefinition(
                $"SELECT {BusinessConnectionColumns} FROM geek_social.business_connections WHERE tenant_id = @tenantId ORDER BY business_id",
                new { tenantId }, cancellationToken: ct)).ConfigureAwait(false);
            return Result<IReadOnlyList<BusinessConnection>>.Success(rows.ToList());
        }, ct);

    public Task<Result<IReadOnlyList<BusinessAsset>>> ListBusinessAssetsAsync(Guid tenantId, CancellationToken ct = default) =>
        GuardAsync("list business assets", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = await conn.QueryAsync<BusinessAsset>(new CommandDefinition(
                $"SELECT {BusinessAssetColumns} FROM geek_social.business_assets WHERE tenant_id = @tenantId ORDER BY kind, display_name, platform_asset_id",
                new { tenantId }, cancellationToken: ct)).ConfigureAwait(false);
            return Result<IReadOnlyList<BusinessAsset>>.Success(rows.ToList());
        }, ct);

    public Task<Result<BusinessCredential>> GetBusinessCredentialAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct = default) =>
        GuardAsync("get a business credential", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var row = await conn.QuerySingleOrDefaultAsync<CredentialReadRow>(new CommandDefinition(
                """
                SELECT id AS Id, token_cipher AS TokenCipher, token_iv AS TokenIv, token_tag AS TokenTag, token_expires_at AS TokenExpiresAt
                FROM geek_social.business_connections WHERE id = @businessConnectionId AND tenant_id = @tenantId
                """, new { businessConnectionId, tenantId }, cancellationToken: ct)).ConfigureAwait(false);

            return row is null
                ? NotFound<BusinessCredential>("No such business.")
                : Result<BusinessCredential>.Success(new BusinessCredential
                {
                    BusinessConnectionId = row.Id,
                    Token = new SocialEncryptedToken
                    {
                        Cipher = row.TokenCipher,
                        Iv = row.TokenIv,
                        Tag = row.TokenTag,
                        ExpiresAt = row.TokenExpiresAt,
                    },
                });
        }, ct);

    public Task<Result<BusinessConnection>> StoreBusinessTokenAsync(Guid tenantId, Guid businessConnectionId, StoreSocialTokenCommand command, CancellationToken ct = default) =>
        GuardAsync("store a business token", async () =>
        {
            if (command is null) return Invalid<BusinessConnection>("A token is required.");
            if (TokenProblem(command.Token) is { } tokenProblem) return Invalid<BusinessConnection>(tokenProblem);

            var row = await _db.BusinessConnections.FirstOrDefaultAsync(b => b.Id == businessConnectionId && b.TenantId == tenantId, ct).ConfigureAwait(false);
            if (row is null) return NotFound<BusinessConnection>("No such business.");

            row.TokenCipher = command.Token.Cipher;
            row.TokenIv = command.Token.Iv;
            row.TokenTag = command.Token.Tag;
            row.TokenExpiresAt = command.Token.ExpiresAt is { } expires ? SocialTime.Normalize(expires) : null;
            row.Status = SocialAccountStatuses.Connected;
            row.Version++;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<BusinessConnection>.Success(ToBusinessConnection(row));
        }, ct);

    public Task<Result<BusinessConnection>> MarkBusinessReconnectRequiredAsync(Guid tenantId, Guid businessConnectionId, CancellationToken ct = default) =>
        GuardAsync("mark a business for reconnection", async () =>
        {
            var row = await _db.BusinessConnections.FirstOrDefaultAsync(b => b.Id == businessConnectionId && b.TenantId == tenantId, ct).ConfigureAwait(false);
            if (row is null) return NotFound<BusinessConnection>("No such business.");

            row.Status = SocialAccountStatuses.ReconnectRequired;
            row.Version++;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<BusinessConnection>.Success(ToBusinessConnection(row));
        }, ct);

    // ----- Posts -----

    public Task<Result<SocialPost>> RecordPostAsync(Guid tenantId, RecordSocialPostCommand command, CancellationToken ct = default) =>
        GuardAsync("record a post", async () =>
        {
            if (command is null) return Invalid<SocialPost>("A post is required.");
            if (command.AccountId == Guid.Empty) return Invalid<SocialPost>("accountId is required.");
            if (string.IsNullOrWhiteSpace(command.PlatformPostId)) return Invalid<SocialPost>("platformPostId is required.");
            if (!SocialPostKinds.All.Contains(command.Kind)) return Invalid<SocialPost>($"Unknown post kind '{command.Kind}'.");

            var platform = await _db.Accounts.AsNoTracking()
                .Where(a => a.Id == command.AccountId && a.TenantId == tenantId)
                .Select(a => a.Platform)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (platform is null) return NotFound<SocialPost>("No such account.");

            var row = new SocialPostRow
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                AccountId = command.AccountId,
                Platform = platform,
                PlatformPostId = command.PlatformPostId.Trim(),
                Kind = command.Kind,
                Text = command.Text ?? string.Empty,
                LinkUrl = command.LinkUrl,
                ImageUrl = command.ImageUrl,
                ScheduledFor = command.ScheduledFor is { } s ? SocialTime.Normalize(s) : null,
                PublishedAt = command.PublishedAt is { } p ? SocialTime.Normalize(p) : null,
                CreatedAt = SocialTime.Normalize(_time.GetUtcNow().UtcDateTime),
            };
            _db.Posts.Add(row);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<SocialPost>.Success(ToPost(row));
        }, ct);

    public Task<Result<IReadOnlyList<SocialPost>>> ListPostsAsync(Guid tenantId, Guid accountId, int limit, CancellationToken ct = default) =>
        GuardAsync("list posts", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = await conn.QueryAsync<SocialPost>(new CommandDefinition(
                $"SELECT {PostColumns} FROM geek_social.social_posts WHERE tenant_id = @tenantId AND account_id = @accountId ORDER BY created_at DESC LIMIT @limit",
                new { tenantId, accountId, limit = ClampLimit(limit) }, cancellationToken: ct)).ConfigureAwait(false);
            return Result<IReadOnlyList<SocialPost>>.Success(rows.ToList());
        }, ct);

    // ----- Engagement events -----

    public Task<Result<bool>> RecordEventAsync(EngagementEvent engagementEvent, CancellationToken ct = default) =>
        GuardAsync("record an event", async () =>
        {
            if (engagementEvent is null) return Invalid<bool>("An event is required.");
            if (!SocialPlatforms.IsKnown(engagementEvent.Platform)) return Invalid<bool>($"Unknown platform '{engagementEvent.Platform}'.");
            if (!EngagementKinds.IsKnown(engagementEvent.Kind)) return Invalid<bool>($"Unknown event kind '{engagementEvent.Kind}'.");
            if (string.IsNullOrWhiteSpace(engagementEvent.PlatformEventId)) return Invalid<bool>("platformEventId is required.");
            if (string.IsNullOrWhiteSpace(engagementEvent.PlatformAccountId)) return Invalid<bool>("platformAccountId is required.");
            if (engagementEvent.OccurredAt == default || engagementEvent.ReceivedAt == default)
                return Invalid<bool>("occurredAt and receivedAt are required.");
            if (engagementEvent.Kind.StartsWith("comment_", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(engagementEvent.PlatformCommentId))
                return Invalid<bool>("A comment event needs platformCommentId.");
            if (engagementEvent.Kind.StartsWith("reaction_", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(engagementEvent.ReactionType))
                return Invalid<bool>("A reaction event needs reactionType.");

            var owner = await _db.Accounts.AsNoTracking()
                .Where(a => a.Platform == engagementEvent.Platform && a.PlatformAccountId == engagementEvent.PlatformAccountId)
                .Select(a => new { a.Id, a.TenantId })
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (owner is null)
                return NotFound<bool>($"No connected {engagementEvent.Platform} account matches the event's account.");

            var received = SocialTime.Normalize(engagementEvent.ReceivedAt);
            var occurred = SocialTime.Normalize(engagementEvent.OccurredAt);
            var capabilities = SocialPlatformCapabilities.For(engagementEvent.Platform);
            DateTime? textExpires = capabilities.CommentTextRetention is { } textRetention && !string.IsNullOrEmpty(engagementEvent.Text)
                ? received + textRetention
                : null;
            DateTime? authorExpires = capabilities.CommenterProfileRetention is { } profileRetention && !string.IsNullOrEmpty(engagementEvent.AuthorDisplayName)
                ? received + profileRetention
                : null;
            var id = engagementEvent.Id == Guid.Empty ? Guid.NewGuid() : engagementEvent.Id;

            var inserted = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO geek_social.engagement_events (
                    id, tenant_id, account_id, platform, platform_event_id, kind, platform_post_id, platform_comment_id,
                    parent_platform_comment_id, author_platform_id, author_display_name, text, reaction_type,
                    occurred_at, received_at, text_expires_at, author_expires_at)
                VALUES (
                    {id}, {owner.TenantId}, {owner.Id}, {engagementEvent.Platform}, {engagementEvent.PlatformEventId}, {engagementEvent.Kind},
                    {engagementEvent.PlatformPostId}, {engagementEvent.PlatformCommentId}, {engagementEvent.ParentPlatformCommentId},
                    {engagementEvent.AuthorPlatformId}, {engagementEvent.AuthorDisplayName}, {engagementEvent.Text}, {engagementEvent.ReactionType},
                    {occurred}, {received}, {textExpires}, {authorExpires})
                ON CONFLICT (platform, platform_event_id) DO NOTHING
                """, ct).ConfigureAwait(false);

            return Result<bool>.Success(inserted == 1);
        }, ct);

    public Task<Result<EngagementEvent>> GetEventAsync(Guid tenantId, Guid eventId, CancellationToken ct = default) =>
        GuardAsync("get an event", async () =>
        {
            var row = await ReadEventAsync(tenantId, eventId, ct).ConfigureAwait(false);
            return row is null ? NotFound<EngagementEvent>("No such event.") : Result<EngagementEvent>.Success(row);
        }, ct);

    public Task<Result<IReadOnlyList<EngagementEvent>>> ListEventsAsync(Guid tenantId, string triageState, Guid? accountId, int limit, CancellationToken ct = default) =>
        GuardAsync("list events", async () =>
        {
            if (!TriageOutcomes.IsKnownFilter(triageState))
                return Invalid<IReadOnlyList<EngagementEvent>>($"Unknown triage state '{triageState}'.");

            // Recovery reads the comments Triage never decided, oldest first; an operator's list is newest first.
            var untriaged = triageState == TriageOutcomes.Untriaged;
            var condition = "e.tenant_id = @tenantId AND " + (untriaged
                ? "e.triage_outcome IS NULL AND e.kind = 'comment_created'"
                : "e.triage_outcome = @triageState");
            var order = untriaged ? "e.received_at ASC" : "e.received_at DESC";

            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = await conn.QueryAsync<EngagementEvent>(new CommandDefinition(
                $"""
                {EventSelect}
                WHERE {condition}
                  AND (@accountId::uuid IS NULL OR e.account_id = @accountId)
                ORDER BY {order}
                LIMIT @limit
                """,
                new { tenantId, triageState, accountId, limit = ClampLimit(limit), now = Now() }, cancellationToken: ct)).ConfigureAwait(false);
            return Result<IReadOnlyList<EngagementEvent>>.Success(rows.ToList());
        }, ct);

    public Task<Result<EngagementEvent>> GetEventAcrossTenantsAsync(Guid eventId, CancellationToken ct = default) =>
        GuardAsync("get an event across tenants", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var row = await conn.QuerySingleOrDefaultAsync<EngagementEvent>(new CommandDefinition(
                $"{EventSelect} WHERE e.id = @eventId", new { eventId, now = Now() }, cancellationToken: ct)).ConfigureAwait(false);
            return row is null ? NotFound<EngagementEvent>("No such event.") : Result<EngagementEvent>.Success(row);
        }, ct);

    public Task<Result<IReadOnlyList<EngagementEvent>>> ListUntriagedEventsAsync(int limit, CancellationToken ct = default) =>
        GuardAsync("list untriaged events", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = await conn.QueryAsync<EngagementEvent>(new CommandDefinition(
                $"""
                {EventSelect}
                WHERE e.triage_outcome IS NULL AND e.kind = 'comment_created'
                ORDER BY e.received_at ASC
                LIMIT @limit
                """,
                new { limit = ClampLimit(limit), now = Now() }, cancellationToken: ct)).ConfigureAwait(false);
            return Result<IReadOnlyList<EngagementEvent>>.Success(rows.ToList());
        }, ct);

    public Task<Result<EngagementEvent>> RecordTriageOutcomeAsync(Guid tenantId, Guid eventId, RecordTriageOutcomeCommand command, CancellationToken ct = default) =>
        GuardAsync("record a triage outcome", async () =>
        {
            if (command is null) return Invalid<EngagementEvent>("An outcome is required.");
            if (!TriageOutcomes.IsKnown(command.Outcome)) return Invalid<EngagementEvent>("outcome must be a triage outcome.");
            if (command.Outcome == TriageOutcomes.Failed && !SocialFailureCodes.IsKnown(command.FailureCode))
                return Invalid<EngagementEvent>("A failed triage needs a known failureCode.");
            if (command.Outcome != TriageOutcomes.Failed && command.FailureCode is not null)
                return Invalid<EngagementEvent>("failureCode belongs only to a failed triage.");
            if (command.At == default) return Invalid<EngagementEvent>("at is required.");

            var outcome = command.Outcome;
            var failure = command.FailureCode;
            DateTime? triagedAt = SocialTime.Normalize(command.At);
            var rerunnable = TriageOutcomes.Rerunnable.ToArray();

            // Lands from no outcome, or from one an operator may re-run; a decided event is never decided twice.
            var changed = await _db.Events
                .Where(e => e.Id == eventId
                    && e.TenantId == tenantId
                    && e.Kind == EngagementKinds.CommentCreated
                    && (e.TriageOutcome == null || rerunnable.Contains(e.TriageOutcome)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.TriageOutcome, outcome)
                    .SetProperty(e => e.TriageFailureCode, failure)
                    .SetProperty(e => e.TriagedAt, triagedAt), ct).ConfigureAwait(false);

            if (changed == 0)
            {
                var current = await ReadEventAsync(tenantId, eventId, ct).ConfigureAwait(false);
                if (current is null) return NotFound<EngagementEvent>("No such event.");
                if (current.Kind != EngagementKinds.CommentCreated) return Invalid<EngagementEvent>("Only comment events are triaged.");
                return Conflict<EngagementEvent>($"The event's triage is already {current.TriageOutcome}.");
            }

            var recorded = await ReadEventAsync(tenantId, eventId, ct).ConfigureAwait(false);
            return recorded is null ? NotFound<EngagementEvent>("No such event.") : Result<EngagementEvent>.Success(recorded);
        }, ct);

    // ----- Reply drafts -----

    public Task<Result<ReplyDraft>> CreateDraftAsync(Guid tenantId, CreateReplyDraftCommand command, CancellationToken ct = default) =>
        GuardAsync("create a draft", async () =>
        {
            if (command is null) return Invalid<ReplyDraft>("A draft is required.");
            if (command.EngagementEventId == Guid.Empty) return Invalid<ReplyDraft>("engagementEventId is required.");
            if (!ReplyCategories.IsKnown(command.Category)) return Invalid<ReplyDraft>($"Unknown category '{command.Category}'.");
            if (string.IsNullOrWhiteSpace(command.DraftText) && string.IsNullOrWhiteSpace(command.NeedsHumanReason))
                return Invalid<ReplyDraft>("A draft needs text, or the reason a person must answer.");

            // A draft the Reviewer refused is recorded rejected, with the text that was refused and the rules it broke.
            List<string>? refusal = null;
            if (command.ReviewRefusal is not null)
            {
                if (command.ReviewRefusal.Count == 0) return Invalid<ReplyDraft>("reviewRefusal, when present, names at least one rule.");
                if (command.ReviewRefusal.Any(rule => !ReviewRules.IsKnown(rule))) return Invalid<ReplyDraft>("reviewRefusal names a rule the Reviewer does not have.");
                if (string.IsNullOrWhiteSpace(command.DraftText)) return Invalid<ReplyDraft>("A refused draft keeps the text that was refused.");
                refusal = command.ReviewRefusal.Distinct().OrderBy(rule => rule, StringComparer.Ordinal).ToList();
            }

            var source = await _db.Events.AsNoTracking()
                .Where(e => e.Id == command.EngagementEventId && e.TenantId == tenantId)
                .Select(e => new { e.AccountId, e.Platform })
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (source is null) return NotFound<ReplyDraft>("No such event.");

            var created = SocialTime.Normalize(_time.GetUtcNow().UtcDateTime);
            var row = new ReplyDraftRow
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                AccountId = source.AccountId,
                EngagementEventId = command.EngagementEventId,
                Platform = source.Platform,
                Category = command.Category,
                DraftText = command.DraftText ?? string.Empty,
                NeedsHumanReason = string.IsNullOrWhiteSpace(command.NeedsHumanReason) ? null : command.NeedsHumanReason.Trim(),
                ReviewRefusal = refusal,
                Status = refusal is null ? ReplyDraftStatuses.Pending : ReplyDraftStatuses.Rejected,
                CreatedAt = created,
                DecidedAt = refusal is null ? null : created,
            };
            _db.Drafts.Add(row);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<ReplyDraft>.Success(ToDraft(row));
        }, ct);

    public Task<Result<ReplyDraft>> GetDraftAsync(Guid tenantId, Guid draftId, CancellationToken ct = default) =>
        GuardAsync("get a draft", async () =>
        {
            var draft = await ReadDraftAsync(tenantId, draftId, ct).ConfigureAwait(false);
            return draft is null ? NotFound<ReplyDraft>("No such draft.") : Result<ReplyDraft>.Success(draft);
        }, ct);

    public Task<Result<IReadOnlyList<ReplyDraft>>> ListDraftsAsync(Guid tenantId, string? status, Guid? accountId, int limit, CancellationToken ct = default) =>
        GuardAsync("list drafts", async () =>
        {
            if (status is not null && !ReplyDraftStatuses.IsKnown(status))
                return Invalid<IReadOnlyList<ReplyDraft>>($"Unknown status '{status}'.");

            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = await conn.QueryAsync<DraftReadRow>(new CommandDefinition(
                $"""
                SELECT {DraftColumns} FROM geek_social.reply_drafts
                WHERE tenant_id = @tenantId
                  AND (@status::text IS NULL OR status = @status)
                  AND (@accountId::uuid IS NULL OR account_id = @accountId)
                ORDER BY created_at DESC
                LIMIT @limit
                """,
                new { tenantId, status, accountId, limit = ClampLimit(limit) }, cancellationToken: ct)).ConfigureAwait(false);
            return Result<IReadOnlyList<ReplyDraft>>.Success(rows.Select(r => r.ToModel()).ToList());
        }, ct);

    public Task<Result<IReadOnlyList<ReplyDraft>>> ListDraftsAcrossTenantsAsync(string status, int limit, CancellationToken ct = default) =>
        GuardAsync("list drafts across tenants", async () =>
        {
            if (!ReplyDraftStatuses.IsKnown(status)) return Invalid<IReadOnlyList<ReplyDraft>>($"Unknown status '{status}'.");

            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = await conn.QueryAsync<DraftReadRow>(new CommandDefinition(
                $"SELECT {DraftColumns} FROM geek_social.reply_drafts WHERE status = @status ORDER BY created_at ASC LIMIT @limit",
                new { status, limit = ClampLimit(limit) }, cancellationToken: ct)).ConfigureAwait(false);
            return Result<IReadOnlyList<ReplyDraft>>.Success(rows.Select(r => r.ToModel()).ToList());
        }, ct);

    public Task<Result<ReplyDraft>> EditDraftAsync(Guid tenantId, Guid draftId, EditReplyDraftCommand command, CancellationToken ct = default) =>
        GuardAsync("edit a draft", async () =>
        {
            if (command is null || string.IsNullOrWhiteSpace(command.DraftText)) return Invalid<ReplyDraft>("draftText is required.");

            var text = command.DraftText;
            var changed = await _db.Drafts
                .Where(d => d.Id == draftId && d.TenantId == tenantId && d.Status == ReplyDraftStatuses.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.DraftText, text), ct).ConfigureAwait(false);

            if (changed == 0)
            {
                var current = await ReadDraftAsync(tenantId, draftId, ct).ConfigureAwait(false);
                return current is null
                    ? NotFound<ReplyDraft>("No such draft.")
                    : Conflict<ReplyDraft>($"The draft is {current.Status} and can no longer be edited.");
            }

            var edited = await ReadDraftAsync(tenantId, draftId, ct).ConfigureAwait(false);
            return edited is null ? NotFound<ReplyDraft>("No such draft.") : Result<ReplyDraft>.Success(edited);
        }, ct);

    public Task<Result<ReplyDraft>> TransitionDraftAsync(Guid tenantId, Guid draftId, TransitionReplyDraftCommand command, CancellationToken ct = default) =>
        GuardAsync("move a draft", async () =>
        {
            if (command is null) return Invalid<ReplyDraft>("A transition is required.");
            if (!ReplyDraftStatuses.IsKnown(command.From) || !ReplyDraftStatuses.IsKnown(command.To))
                return Invalid<ReplyDraft>("from and to must be draft statuses.");
            if (!ReplyDraftStatuses.CanTransition(command.From, command.To))
                return Invalid<ReplyDraft>($"A draft cannot move from {command.From} to {command.To}.");
            if (command.To == ReplyDraftStatuses.Sent && string.IsNullOrWhiteSpace(command.SentPlatformCommentId))
                return Invalid<ReplyDraft>("A sent draft needs sentPlatformCommentId, the id the platform returned.");
            if (command.To != ReplyDraftStatuses.Sent && command.SentPlatformCommentId is not null)
                return Invalid<ReplyDraft>("sentPlatformCommentId belongs only to a sent draft.");
            if (command.To == ReplyDraftStatuses.Failed && !SocialFailureCodes.IsKnown(command.FailureCode))
                return Invalid<ReplyDraft>("A failed draft needs a known failureCode.");
            if (command.To != ReplyDraftStatuses.Failed && command.FailureCode is not null)
                return Invalid<ReplyDraft>("failureCode belongs only to a failed draft.");
            if (command.At == default) return Invalid<ReplyDraft>("at is required.");

            var at = SocialTime.Normalize(command.At);
            var to = command.To;
            var sentId = command.SentPlatformCommentId;
            var failure = command.FailureCode;
            DateTime? decidedAt = to is ReplyDraftStatuses.Approved or ReplyDraftStatuses.Rejected ? at : null;
            DateTime? startedAt = to == ReplyDraftStatuses.Sending ? at : null;

            var query = _db.Drafts.Where(d => d.Id == draftId && d.TenantId == tenantId && d.Status == command.From);
            if (to == ReplyDraftStatuses.Sending)
            {
                // A send never begins from an account that is paused or must be reconnected.
                query = query.Where(d => _db.Accounts.Any(a =>
                    a.Id == d.AccountId && !a.SendsDisabled && a.Status == SocialAccountStatuses.Connected));
            }

            var changed = await query.ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, to)
                .SetProperty(d => d.SentPlatformCommentId, sentId)
                .SetProperty(d => d.FailureCode, failure)
                .SetProperty(d => d.DecidedAt, d => decidedAt ?? d.DecidedAt)
                .SetProperty(d => d.SendingStartedAt, d => startedAt ?? d.SendingStartedAt), ct).ConfigureAwait(false);

            if (changed == 0)
            {
                var current = await ReadDraftAsync(tenantId, draftId, ct).ConfigureAwait(false);
                if (current is null) return NotFound<ReplyDraft>("No such draft.");
                if (current.Status == command.From && to == ReplyDraftStatuses.Sending)
                    return Conflict<ReplyDraft>("Sends are paused for this account, or it must be reconnected first.");
                return Conflict<ReplyDraft>($"The draft is {current.Status}, not {command.From}.");
            }

            var moved = await ReadDraftAsync(tenantId, draftId, ct).ConfigureAwait(false);
            return moved is null ? NotFound<ReplyDraft>("No such draft.") : Result<ReplyDraft>.Success(moved);
        }, ct);

    // ----- Audit -----

    public Task<Result<ActionAudit>> RecordAuditAsync(Guid tenantId, ActionAudit audit, CancellationToken ct = default) =>
        GuardAsync("record an audit row", async () =>
        {
            if (audit is null) return Invalid<ActionAudit>("An audit row is required.");
            if (!SocialPlatforms.IsKnown(audit.Platform)) return Invalid<ActionAudit>($"Unknown platform '{audit.Platform}'.");
            if (!ActionKinds.All.Contains(audit.Action)) return Invalid<ActionAudit>($"Unknown action '{audit.Action}'.");
            if (!ActionOutcomes.All.Contains(audit.Outcome)) return Invalid<ActionAudit>($"Unknown outcome '{audit.Outcome}'.");
            if (audit.Outcome != ActionOutcomes.Succeeded && !SocialFailureCodes.IsKnown(audit.FailureCode))
                return Invalid<ActionAudit>("A failed or unknown outcome needs a known failureCode.");
            if (audit.OccurredAt == default) return Invalid<ActionAudit>("occurredAt is required.");

            var row = new ActionAuditRow
            {
                Id = audit.Id == Guid.Empty ? Guid.NewGuid() : audit.Id,
                TenantId = tenantId,
                AccountId = audit.AccountId,
                Platform = audit.Platform,
                Action = audit.Action,
                Outcome = audit.Outcome,
                PlatformObjectId = audit.PlatformObjectId,
                ReplyDraftId = audit.ReplyDraftId,
                FailureCode = audit.FailureCode,
                FailureDetail = audit.FailureDetail,
                ActorUserId = audit.ActorUserId,
                OccurredAt = SocialTime.Normalize(audit.OccurredAt),
            };
            _db.Audit.Add(row);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<ActionAudit>.Success(ToAudit(row));
        }, ct);

    public Task<Result<IReadOnlyList<ActionAudit>>> ListAuditAsync(Guid tenantId, Guid? accountId, int limit, CancellationToken ct = default) =>
        GuardAsync("list audit rows", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = await conn.QueryAsync<ActionAudit>(new CommandDefinition(
                $"""
                SELECT {AuditColumns} FROM geek_social.action_audit
                WHERE tenant_id = @tenantId
                  AND (@accountId::uuid IS NULL OR account_id = @accountId)
                ORDER BY occurred_at DESC
                LIMIT @limit
                """,
                new { tenantId, accountId, limit = ClampLimit(limit) }, cancellationToken: ct)).ConfigureAwait(false);
            return Result<IReadOnlyList<ActionAudit>>.Success(rows.ToList());
        }, ct);

    // ----- Status -----

    public Task<Result<SocialStepFailure>> RecordStepFailureAsync(RecordSocialStepFailureCommand command, CancellationToken ct = default) =>
        GuardAsync("record a step failure", async () =>
        {
            if (command is null) return Invalid<SocialStepFailure>("A step failure is required.");
            if (command.TenantId == Guid.Empty) return Invalid<SocialStepFailure>("tenantId is a tenant id or null.");
            var step = command.Step?.Trim() ?? string.Empty;
            if (step.Length is 0 or > 100) return Invalid<SocialStepFailure>("step is required, at most 100 characters.");
            if (command.Code is null || !FailureCode.IsMatch(command.Code))
                return Invalid<SocialStepFailure>("code is required: lower-case letters and underscores, at most 64.");
            if (command.At == default) return Invalid<SocialStepFailure>("at is required.");

            var row = new SocialStepFailureRow
            {
                Id = Guid.NewGuid(),
                TenantId = command.TenantId,
                Step = step,
                Code = command.Code,
                OccurredAt = SocialTime.Normalize(command.At),
            };
            _db.StepFailures.Add(row);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<SocialStepFailure>.Success(new SocialStepFailure
            {
                Id = row.Id,
                TenantId = row.TenantId,
                Step = row.Step,
                Code = row.Code,
                OccurredAt = row.OccurredAt,
            });
        }, ct);

    public Task<Result<SocialTenantStatus>> GetTenantStatusAsync(Guid tenantId, int failureLimit, CancellationToken ct = default) =>
        GuardAsync("read a tenant's status", async () =>
        {
            if (tenantId == Guid.Empty) return Invalid<SocialTenantStatus>("tenantId is required.");
            var limit = failureLimit <= 0 ? SocialStepFailures.MaxListed : Math.Min(failureLimit, SocialStepFailures.MaxListed);

            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var comments = await conn.QuerySingleAsync<SocialCommentCounts>(new CommandDefinition(
                $"""
                SELECT
                    count(*) FILTER (WHERE kind = '{EngagementKinds.CommentCreated}' AND triage_outcome IS NULL)::int AS Undecided,
                    count(*) FILTER (WHERE triage_outcome = '{TriageOutcomes.ReplyNeeded}')::int AS ReplyNeeded,
                    count(*) FILTER (WHERE triage_outcome = '{TriageOutcomes.NoReplyNeeded}')::int AS NoReplyNeeded,
                    count(*) FILTER (WHERE triage_outcome = '{TriageOutcomes.BlockedNoClearance}')::int AS BlockedNoClearance,
                    count(*) FILTER (WHERE triage_outcome = '{TriageOutcomes.Failed}')::int AS Failed
                FROM geek_social.engagement_events
                WHERE tenant_id = @tenantId
                """,
                new { tenantId }, cancellationToken: ct)).ConfigureAwait(false);

            var drafts = await conn.QuerySingleAsync<SocialDraftCounts>(new CommandDefinition(
                $"""
                SELECT
                    count(*) FILTER (WHERE status = '{ReplyDraftStatuses.Pending}')::int AS Pending,
                    count(*) FILTER (WHERE status = '{ReplyDraftStatuses.Approved}')::int AS Approved,
                    count(*) FILTER (WHERE status = '{ReplyDraftStatuses.Sending}')::int AS Sending,
                    count(*) FILTER (WHERE status = '{ReplyDraftStatuses.Sent}')::int AS Sent,
                    count(*) FILTER (WHERE status = '{ReplyDraftStatuses.Failed}')::int AS Failed,
                    count(*) FILTER (WHERE status = '{ReplyDraftStatuses.Rejected}')::int AS Rejected
                FROM geek_social.reply_drafts
                WHERE tenant_id = @tenantId
                """,
                new { tenantId }, cancellationToken: ct)).ConfigureAwait(false);

            var failures = await conn.QueryAsync<SocialStepFailure>(new CommandDefinition(
                $"""
                SELECT {FailureColumns} FROM geek_social.step_failures
                WHERE tenant_id = @tenantId OR tenant_id IS NULL
                ORDER BY occurred_at DESC
                LIMIT @limit
                """,
                new { tenantId, limit }, cancellationToken: ct)).ConfigureAwait(false);

            return Result<SocialTenantStatus>.Success(new SocialTenantStatus
            {
                Comments = comments,
                Drafts = drafts,
                Failures = failures.ToList(),
            });
        }, ct);

    // ----- Removing an account -----

    public Task<Result<SocialDisconnectCounts>> RemoveAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
        GuardAsync("remove an account", async () =>
        {
            if (tenantId == Guid.Empty || accountId == Guid.Empty) return Invalid<SocialDisconnectCounts>("A tenant and an account are required.");

            var exists = await _db.Accounts.AsNoTracking().AnyAsync(a => a.Id == accountId && a.TenantId == tenantId, ct).ConfigureAwait(false);
            if (!exists) return NotFound<SocialDisconnectCounts>("No such account.");

            await using var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var counts = await DeleteAccountRowsAsync(tenantId, accountId, ct).ConfigureAwait(false);
            if (counts is null)
                return Result<SocialDisconnectCounts>.Failure("The account was not removed, so nothing was deleted.", SocialFailureCodes.Conflict);

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return Result<SocialDisconnectCounts>.Success(counts);
        }, ct);

    /// <summary>Children first: an action row points at a draft and at the account, a draft at a comment and at the account. Null when the account row itself was not there to delete. Call inside a transaction.</summary>
    private async Task<SocialDisconnectCounts?> DeleteAccountRowsAsync(Guid tenantId, Guid accountId, CancellationToken ct)
    {
        var counts = new SocialDisconnectCounts
        {
            ActionRows = await _db.Audit.Where(a => a.TenantId == tenantId && a.AccountId == accountId).ExecuteDeleteAsync(ct).ConfigureAwait(false),
            ReplyDrafts = await _db.Drafts.Where(d => d.TenantId == tenantId && d.AccountId == accountId).ExecuteDeleteAsync(ct).ConfigureAwait(false),
            Comments = await _db.Events.Where(e => e.TenantId == tenantId && e.AccountId == accountId).ExecuteDeleteAsync(ct).ConfigureAwait(false),
            Posts = await _db.Posts.Where(p => p.TenantId == tenantId && p.AccountId == accountId).ExecuteDeleteAsync(ct).ConfigureAwait(false),
        };
        var removed = await _db.Accounts.Where(a => a.Id == accountId && a.TenantId == tenantId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        return removed == 1 ? counts : null;
    }

    public Task<Result<int>> RemoveAccountsOfPlatformUserAsync(
        IReadOnlyList<string> platforms, string platformUserId, string? confirmationCode, DateTime at, CancellationToken ct = default) =>
        RemoveAccountsOfPlatformUserAsync(platforms, platformUserId, confirmationCode, at, 0, ct);

    public Task<Result<int>> RemoveAccountsOfPlatformUserAsync(
        IReadOnlyList<string> platforms, string platformUserId, string? confirmationCode, DateTime at, int additionalAccountsRemoved, CancellationToken ct = default) =>
        GuardAsync("remove a platform user's accounts", async () =>
        {
            if (platforms is null || platforms.Count == 0) return Invalid<int>("At least one platform is required.");
            foreach (var platform in platforms)
            {
                if (!SocialPlatforms.IsKnown(platform)) return Invalid<int>($"Unknown platform '{platform}'.");
            }

            if (string.IsNullOrWhiteSpace(platformUserId)) return Invalid<int>("A platform user id is required.");
            if (at == default) return Invalid<int>("at is required.");
            if (confirmationCode is not null && (confirmationCode.Length is < 8 or > 64)) return Invalid<int>("A confirmation code is 8 to 64 characters.");
            if (additionalAccountsRemoved < 0) return Invalid<int>("additionalAccountsRemoved cannot be negative.");

            var userId = platformUserId.Trim();
            var platformNames = platforms.Distinct().ToList();
            var targets = await _db.Accounts.AsNoTracking()
                .Where(a => platformNames.Contains(a.Platform) && a.PlatformUserId == userId)
                .Select(a => new { a.Id, a.TenantId })
                .ToListAsync(ct).ConfigureAwait(false);

            await using var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            foreach (var target in targets)
            {
                if (await DeleteAccountRowsAsync(target.TenantId, target.Id, ct).ConfigureAwait(false) is null)
                    return Result<int>.Failure("An account was not removed, so nothing was deleted.", SocialFailureCodes.Conflict);
            }

            var totalRemoved = targets.Count + additionalAccountsRemoved;
            if (confirmationCode is not null)
            {
                _db.MetaDeletionRequests.Add(new MetaDeletionRequestRow
                {
                    ConfirmationCode = confirmationCode,
                    RequestedAt = SocialTime.Normalize(at),
                    Status = totalRemoved > 0 ? SocialDeletionStatuses.Completed : SocialDeletionStatuses.NothingFound,
                    AccountsRemoved = totalRemoved,
                });
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return Result<int>.Success(totalRemoved);
        }, ct);

    public Task<Result<SocialDeletionRequest>> GetDeletionRequestAsync(string confirmationCode, CancellationToken ct = default) =>
        GuardAsync("read a deletion request", async () =>
        {
            if (string.IsNullOrWhiteSpace(confirmationCode)) return Invalid<SocialDeletionRequest>("A confirmation code is required.");

            var row = await _db.MetaDeletionRequests.AsNoTracking().FirstOrDefaultAsync(r => r.ConfirmationCode == confirmationCode, ct).ConfigureAwait(false);
            return row is null
                ? NotFound<SocialDeletionRequest>("No such deletion request.")
                : Result<SocialDeletionRequest>.Success(new SocialDeletionRequest
                {
                    ConfirmationCode = row.ConfirmationCode,
                    RequestedAt = DateTime.SpecifyKind(row.RequestedAt, DateTimeKind.Utc),
                    Status = row.Status,
                    AccountsRemoved = row.AccountsRemoved,
                });
        }, ct);

    // ----- Held posts -----

    public Task<Result<HeldPost>> HoldPostAsync(Guid tenantId, HoldPostCommand command, CancellationToken ct = default) =>
        GuardAsync("hold a post", async () =>
        {
            if (command is null) return Invalid<HeldPost>("A post is required.");
            if (string.IsNullOrWhiteSpace(command.Text)) return Invalid<HeldPost>("A post needs text.");
            if (string.IsNullOrWhiteSpace(command.ActorUserId)) return Invalid<HeldPost>("actorUserId is required.");
            if (command.PublishAt == default) return Invalid<HeldPost>("publishAt is required.");
            if (command.At == default) return Invalid<HeldPost>("at is required.");
            if (command.Targets is null || command.Targets.Count == 0) return Invalid<HeldPost>("A held post needs at least one account.");
            if (command.Targets.Any(t => t.AccountId == Guid.Empty)) return Invalid<HeldPost>("Every target needs an accountId.");
            if (command.Targets.Select(t => t.AccountId).Distinct().Count() != command.Targets.Count)
                return Invalid<HeldPost>("An account can be a target of a post only once.");
            var badKind = command.Targets.FirstOrDefault(t => !SocialPostKinds.All.Contains(t.Kind));
            if (badKind is not null) return Invalid<HeldPost>($"Unknown post kind '{badKind.Kind}'.");

            var accountIds = command.Targets.Select(t => t.AccountId).ToArray();
            var platforms = await _db.Accounts.AsNoTracking()
                .Where(a => a.TenantId == tenantId && accountIds.Contains(a.Id))
                .Select(a => new { a.Id, a.Platform })
                .ToDictionaryAsync(a => a.Id, a => a.Platform, ct).ConfigureAwait(false);
            if (platforms.Count != accountIds.Length) return NotFound<HeldPost>("No such account.");

            var held = new HeldPostRow
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ActorUserId = command.ActorUserId.Trim(),
                Text = command.Text,
                ImageUrl = command.ImageUrl,
                VideoUrl = command.VideoUrl,
                LinkUrl = command.LinkUrl,
                LinkTitle = command.LinkTitle,
                LinkDescription = command.LinkDescription,
                ApprovedLink = command.ApprovedLink,
                PublishAt = SocialTime.Normalize(command.PublishAt),
                Status = SocialHeldPostStatuses.Queued,
                CreatedAt = SocialTime.Normalize(command.At),
            };
            _db.HeldPosts.Add(held);
            foreach (var target in command.Targets)
            {
                _db.HeldPostTargets.Add(new HeldPostTargetRow
                {
                    Id = Guid.NewGuid(),
                    HeldPostId = held.Id,
                    AccountId = target.AccountId,
                    Platform = platforms[target.AccountId],
                    Kind = target.Kind,
                    Status = SocialHeldTargetStatuses.Queued,
                });
            }

            // One SaveChanges is one transaction: the post and its targets are stored together or not at all.
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);

            var stored = await ReadHeldPostAsync(held.Id, tenantId, ct).ConfigureAwait(false);
            return stored is null ? NotFound<HeldPost>("No such post.") : Result<HeldPost>.Success(stored);
        }, ct);

    public Task<Result<IReadOnlyList<HeldPost>>> ListHeldPostsAsync(Guid tenantId, int limit, CancellationToken ct = default) =>
        GuardAsync("list held posts", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = (await conn.QueryAsync<HeldPostReadRow>(new CommandDefinition(
                $"SELECT {HeldPostColumns} FROM geek_social.held_posts WHERE tenant_id = @tenantId ORDER BY created_at DESC LIMIT @limit",
                new { tenantId, limit = ClampLimit(limit) }, cancellationToken: ct)).ConfigureAwait(false)).ToList();

            var targets = await ReadHeldTargetsAsync(conn, rows.Select(r => r.Id).ToArray(), ct).ConfigureAwait(false);
            var posts = rows.Select(r =>
            {
                var own = targets.TryGetValue(r.Id, out var list) ? list : new List<HeldPostTarget>();
                var post = r.ToModel(own);
                // An account removed since the post was held can leave a queued post with nowhere to go. It will be
                // cancelled when its timer fires; until then the person is shown that, not a promise it cannot keep.
                if (post.Status == SocialHeldPostStatuses.Queued && own.Count == 0)
                    post.Status = SocialHeldPostStatuses.Cancelled;
                return post;
            }).ToList();
            return Result<IReadOnlyList<HeldPost>>.Success(posts);
        }, ct);

    public Task<Result<IReadOnlyList<HeldPost>>> ListQueuedHeldPostsAsync(CancellationToken ct = default) =>
        GuardAsync("list queued held posts", async () =>
        {
            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var rows = await conn.QueryAsync<HeldPostReadRow>(new CommandDefinition(
                $"SELECT {HeldPostColumns} FROM geek_social.held_posts WHERE status = 'queued' ORDER BY publish_at",
                cancellationToken: ct)).ConfigureAwait(false);
            return Result<IReadOnlyList<HeldPost>>.Success(rows.Select(r => r.ToModel(Array.Empty<HeldPostTarget>())).ToList());
        }, ct);

    public Task<Result<HeldPost>> CancelHeldPostAsync(Guid tenantId, Guid heldPostId, HeldPostAtCommand command, CancellationToken ct = default) =>
        GuardAsync("cancel a held post", async () =>
        {
            if (command is null || command.At == default) return Invalid<HeldPost>("at is required.");
            var at = SocialTime.Normalize(command.At);

            await using var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            // The one statement that decides a race with the timer: only a post still queued is cancelled.
            var changed = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE geek_social.held_posts
                SET status = 'cancelled', finished_at = {at}
                WHERE id = {heldPostId} AND tenant_id = {tenantId} AND status = 'queued'
                """, ct).ConfigureAwait(false);
            if (changed == 0)
            {
                var current = await ReadHeldPostAsync(heldPostId, tenantId, ct).ConfigureAwait(false);
                if (current is null) return NotFound<HeldPost>("No such post.");
                return Conflict<HeldPost>(current.Status == SocialHeldPostStatuses.Processing
                    ? "This post is already being sent and can no longer be cancelled."
                    : $"This post is already {current.Status.Replace('_', ' ')} and can no longer be cancelled.");
            }

            await _db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE geek_social.held_post_targets SET status = 'cancelled'
                WHERE held_post_id = {heldPostId} AND status = 'queued'
                """, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);

            var cancelled = await ReadHeldPostAsync(heldPostId, tenantId, ct).ConfigureAwait(false);
            return cancelled is null ? NotFound<HeldPost>("No such post.") : Result<HeldPost>.Success(cancelled);
        }, ct);

    public Task<Result<HeldPost>> ClaimHeldPostAsync(Guid heldPostId, HeldPostAtCommand command, CancellationToken ct = default) =>
        GuardAsync("claim a held post", async () =>
        {
            if (command is null || command.At == default) return Invalid<HeldPost>("at is required.");
            var at = SocialTime.Normalize(command.At);

            // One statement: two containers that both fire a timer for the same post cannot both win.
            var changed = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE geek_social.held_posts
                SET status = 'processing', claimed_at = {at}
                WHERE id = {heldPostId} AND status = 'queued'
                """, ct).ConfigureAwait(false);

            var current = await ReadHeldPostAsync(heldPostId, null, ct).ConfigureAwait(false);
            if (current is null) return NotFound<HeldPost>("No such post.");
            if (changed == 0) return Conflict<HeldPost>($"The post is {current.Status}, not queued.");
            return Result<HeldPost>.Success(current);
        }, ct);

    public Task<Result<HeldPostTarget>> RecordHeldTargetOutcomeAsync(Guid heldPostId, Guid targetId, RecordHeldTargetOutcomeCommand command, CancellationToken ct = default) =>
        GuardAsync("record a held post's outcome", async () =>
        {
            if (command is null) return Invalid<HeldPostTarget>("An outcome is required.");
            if (command.At == default) return Invalid<HeldPostTarget>("at is required.");
            if (command.Status == SocialHeldTargetStatuses.Queued || !SocialHeldTargetStatuses.All.Contains(command.Status))
                return Invalid<HeldPostTarget>($"Unknown target outcome '{command.Status}'.");
            if (command.Status == SocialHeldTargetStatuses.Published && string.IsNullOrWhiteSpace(command.PlatformPostId))
                return Invalid<HeldPostTarget>("A published target needs the platform's post id.");
            if (command.Status != SocialHeldTargetStatuses.Published && !string.IsNullOrWhiteSpace(command.PlatformPostId))
                return Invalid<HeldPostTarget>("Only a published target carries a platform post id.");

            var at = SocialTime.Normalize(command.At);
            // Processing marks the send begun; it can only follow queued. Every other outcome ends it, from queued
            // (never tried: missed or cancelled) or from processing (tried).
            var allowedFrom = command.Status == SocialHeldTargetStatuses.Processing
                ? new[] { SocialHeldTargetStatuses.Queued }
                : new[] { SocialHeldTargetStatuses.Queued, SocialHeldTargetStatuses.Processing };
            DateTime? attemptedAt = command.Status is SocialHeldTargetStatuses.Missed or SocialHeldTargetStatuses.Cancelled ? null : at;
            var platformPostId = command.Status == SocialHeldTargetStatuses.Published ? command.PlatformPostId!.Trim() : null;

            var changed = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE geek_social.held_post_targets
                SET status = {command.Status},
                    platform_post_id = {platformPostId},
                    failure_code = {command.FailureCode},
                    failure_text = {command.FailureText},
                    attempted_at = COALESCE(attempted_at, {attemptedAt})
                WHERE id = {targetId} AND held_post_id = {heldPostId} AND status = ANY({allowedFrom})
                  AND EXISTS (SELECT 1 FROM geek_social.held_posts p WHERE p.id = {heldPostId} AND p.status = 'processing')
                """, ct).ConfigureAwait(false);

            using var conn = await OpenAsync(ct).ConfigureAwait(false);
            var targets = await ReadHeldTargetsAsync(conn, new[] { heldPostId }, ct).ConfigureAwait(false);
            var target = targets.TryGetValue(heldPostId, out var list) ? list.FirstOrDefault(t => t.Id == targetId) : null;
            if (target is null) return NotFound<HeldPostTarget>("No such target.");
            if (changed == 0)
                return Conflict<HeldPostTarget>($"The target is {target.Status}, or its post is not being sent; its outcome was not changed.");
            return Result<HeldPostTarget>.Success(target);
        }, ct);

    public Task<Result<HeldPost>> FinishHeldPostAsync(Guid heldPostId, FinishHeldPostCommand command, CancellationToken ct = default) =>
        GuardAsync("finish a held post", async () =>
        {
            if (command is null || command.At == default) return Invalid<HeldPost>("at is required.");
            if (!SocialHeldPostStatuses.IsFinished(command.Status))
                return Invalid<HeldPost>($"'{command.Status}' is not a state a held post finishes in.");

            var current = await ReadHeldPostAsync(heldPostId, null, ct).ConfigureAwait(false);
            if (current is null) return NotFound<HeldPost>("No such post.");
            if (current.Status != SocialHeldPostStatuses.Processing)
                return Conflict<HeldPost>($"The post is {current.Status}, not being sent.");
            if (current.Targets.Any(t => t.Status is SocialHeldTargetStatuses.Queued or SocialHeldTargetStatuses.Processing))
                return Conflict<HeldPost>("A target of the post has no outcome yet.");

            var disagreement = FinishDisagreement(command.Status, current.Targets);
            if (disagreement is not null) return Invalid<HeldPost>(disagreement);

            var at = SocialTime.Normalize(command.At);
            var changed = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE geek_social.held_posts
                SET status = {command.Status}, finished_at = {at}
                WHERE id = {heldPostId} AND status = 'processing'
                """, ct).ConfigureAwait(false);
            if (changed == 0) return Conflict<HeldPost>("The post changed while it was being finished.");

            var finished = await ReadHeldPostAsync(heldPostId, null, ct).ConfigureAwait(false);
            return finished is null ? NotFound<HeldPost>("No such post.") : Result<HeldPost>.Success(finished);
        }, ct);

    public Task<Result<SocialStaleHeldPosts>> FailStaleHeldPostsAsync(FailStaleHeldPostsCommand command, CancellationToken ct = default) =>
        GuardAsync("fail stale held posts", async () =>
        {
            if (command is null || command.ClaimedBefore == default || command.At == default)
                return Invalid<SocialStaleHeldPosts>("claimedBefore and at are required.");

            var before = SocialTime.Normalize(command.ClaimedBefore);
            var at = SocialTime.Normalize(command.At);
            var stale = await _db.HeldPosts.AsNoTracking()
                .Where(p => p.Status == SocialHeldPostStatuses.Processing && p.ClaimedAt != null && p.ClaimedAt < before)
                .Select(p => p.Id)
                .ToListAsync(ct).ConfigureAwait(false);

            var failed = new List<Guid>();
            await using var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            foreach (var id in stale)
            {
                // A send that had begun may have reached the platform: unknown, never sent again. A target that never
                // began was not sent, and says so.
                await _db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE geek_social.held_post_targets
                    SET status = 'outcome_unknown', failure_code = {SocialFailureCodes.OutcomeUnknown},
                        failure_text = 'GeekSocial restarted while this was being sent. It may have published. Check the account on its network. It will not be sent again.'
                    WHERE held_post_id = {id} AND status = 'processing'
                    """, ct).ConfigureAwait(false);
                await _db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE geek_social.held_post_targets
                    SET status = 'missed', failure_code = {SocialHeldFailureCodes.Interrupted},
                        failure_text = 'GeekSocial restarted before this account''s turn. Nothing was sent to it.'
                    WHERE held_post_id = {id} AND status = 'queued'
                    """, ct).ConfigureAwait(false);

                var published = await _db.HeldPostTargets.AsNoTracking()
                    .CountAsync(t => t.HeldPostId == id && t.Status == SocialHeldTargetStatuses.Published, ct).ConfigureAwait(false);
                var total = await _db.HeldPostTargets.AsNoTracking().CountAsync(t => t.HeldPostId == id, ct).ConfigureAwait(false);
                var status = total == 0 ? SocialHeldPostStatuses.Cancelled
                    : published == total ? SocialHeldPostStatuses.Published
                    : published > 0 ? SocialHeldPostStatuses.PartlyPublished
                    : SocialHeldPostStatuses.Failed;

                var changed = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE geek_social.held_posts SET status = {status}, finished_at = {at}
                    WHERE id = {id} AND status = 'processing'
                    """, ct).ConfigureAwait(false);
                if (changed == 1) failed.Add(id);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return Result<SocialStaleHeldPosts>.Success(new SocialStaleHeldPosts { HeldPostIds = failed });
        }, ct);

    /// <summary>Null when the state a caller finishes a post in agrees with what its targets recorded, otherwise why not.</summary>
    private static string? FinishDisagreement(string status, IReadOnlyList<HeldPostTarget> targets)
    {
        var published = targets.Count(t => t.Status == SocialHeldTargetStatuses.Published);
        return status switch
        {
            SocialHeldPostStatuses.Published when targets.Count == 0 || published != targets.Count =>
                "A post is published only when every account published.",
            SocialHeldPostStatuses.PartlyPublished when published == 0 || published == targets.Count =>
                "A post is partly published only when some accounts published and some did not.",
            SocialHeldPostStatuses.Failed or SocialHeldPostStatuses.Missed or SocialHeldPostStatuses.Cancelled when published > 0 =>
                $"A post that published to an account cannot finish as {status}.",
            _ => null,
        };
    }

    /// <summary>One held post with its targets, optionally only if it belongs to the tenant; null when there is none.</summary>
    private async Task<HeldPost?> ReadHeldPostAsync(Guid heldPostId, Guid? tenantId, CancellationToken ct)
    {
        using var conn = await OpenAsync(ct).ConfigureAwait(false);
        var row = tenantId is { } tenant
            ? await conn.QuerySingleOrDefaultAsync<HeldPostReadRow>(new CommandDefinition(
                $"SELECT {HeldPostColumns} FROM geek_social.held_posts WHERE id = @heldPostId AND tenant_id = @tenant",
                new { heldPostId, tenant }, cancellationToken: ct)).ConfigureAwait(false)
            : await conn.QuerySingleOrDefaultAsync<HeldPostReadRow>(new CommandDefinition(
                $"SELECT {HeldPostColumns} FROM geek_social.held_posts WHERE id = @heldPostId",
                new { heldPostId }, cancellationToken: ct)).ConfigureAwait(false);
        if (row is null) return null;

        var targets = await ReadHeldTargetsAsync(conn, new[] { heldPostId }, ct).ConfigureAwait(false);
        return row.ToModel(targets.TryGetValue(heldPostId, out var list) ? list : new List<HeldPostTarget>());
    }

    private static async Task<Dictionary<Guid, List<HeldPostTarget>>> ReadHeldTargetsAsync(IDbConnection conn, Guid[] heldPostIds, CancellationToken ct)
    {
        if (heldPostIds.Length == 0) return new Dictionary<Guid, List<HeldPostTarget>>();
        var rows = await conn.QueryAsync<HeldPostTarget>(new CommandDefinition(
            $"SELECT {HeldTargetColumns} FROM geek_social.held_post_targets WHERE held_post_id = ANY(@heldPostIds) ORDER BY platform, id",
            new { heldPostIds }, cancellationToken: ct)).ConfigureAwait(false);
        return rows.GroupBy(t => t.HeldPostId).ToDictionary(g => g.Key, g => g.ToList());
    }

    // ----- Retention and recovery -----

    public Task<Result<SocialPurgeResult>> PurgeExpiredAsync(DateTime asOf, CancellationToken ct = default) =>
        GuardAsync("purge expired events", async () =>
        {
            if (asOf == default) return Invalid<SocialPurgeResult>("asOf is required.");

            var cutoff = SocialTime.Normalize(asOf);
            var scrubbed = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE geek_social.engagement_events
                SET text = CASE WHEN text_expires_at IS NOT NULL AND text_expires_at <= {cutoff} THEN NULL ELSE text END,
                    author_display_name = CASE WHEN author_expires_at IS NOT NULL AND author_expires_at <= {cutoff} THEN NULL ELSE author_display_name END
                WHERE (text IS NOT NULL AND text_expires_at IS NOT NULL AND text_expires_at <= {cutoff})
                   OR (author_display_name IS NOT NULL AND author_expires_at IS NOT NULL AND author_expires_at <= {cutoff})
                """, ct).ConfigureAwait(false);

            var failuresBefore = cutoff - SocialStepFailures.Retention;
            var failuresDeleted = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM geek_social.step_failures WHERE occurred_at <= {failuresBefore}
                """, ct).ConfigureAwait(false);

            var requestsDeleted = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM geek_social.meta_deletion_requests WHERE requested_at <= {failuresBefore}
                """, ct).ConfigureAwait(false);

            // A finished held post carries the post's text, so it follows the same rolling purge. Its targets go with it
            // (ON DELETE CASCADE). A post still queued or being sent is never deleted here.
            var heldDeleted = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM geek_social.held_posts
                WHERE status NOT IN ('queued', 'processing') AND finished_at <= {failuresBefore}
                """, ct).ConfigureAwait(false);

            return Result<SocialPurgeResult>.Success(new SocialPurgeResult
            {
                EventsScrubbed = scrubbed,
                FailuresDeleted = failuresDeleted,
                DeletionRequestsDeleted = requestsDeleted,
                HeldPostsDeleted = heldDeleted,
            });
        }, ct);

    public Task<Result<SocialInterruptedSends>> FailInterruptedSendsAsync(DateTime at, CancellationToken ct = default) =>
        GuardAsync("fail interrupted sends", async () =>
        {
            if (at == default) return Invalid<SocialInterruptedSends>("at is required.");

            var cutoff = SocialTime.Normalize(at);
            var candidates = await _db.Drafts.AsNoTracking()
                .Where(d => d.Status == ReplyDraftStatuses.Sending && (d.SendingStartedAt == null || d.SendingStartedAt < cutoff))
                .Select(d => new { d.Id, d.TenantId, d.AccountId, d.Platform })
                .ToListAsync(ct).ConfigureAwait(false);

            var failed = new List<Guid>();
            await using var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            foreach (var candidate in candidates)
            {
                var id = candidate.Id;
                var changed = await _db.Drafts
                    .Where(d => d.Id == id && d.Status == ReplyDraftStatuses.Sending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.Status, ReplyDraftStatuses.Failed)
                        .SetProperty(d => d.FailureCode, SocialFailureCodes.OutcomeUnknown), ct).ConfigureAwait(false);
                if (changed != 1) continue;

                _db.Audit.Add(new ActionAuditRow
                {
                    Id = Guid.NewGuid(),
                    TenantId = candidate.TenantId,
                    AccountId = candidate.AccountId,
                    Platform = candidate.Platform,
                    Action = ActionKinds.Reply,
                    Outcome = ActionOutcomes.OutcomeUnknown,
                    ReplyDraftId = id,
                    FailureCode = SocialFailureCodes.OutcomeUnknown,
                    FailureDetail = "The service restarted while this reply was being sent. Check the platform before sending again; it is never resent automatically.",
                    OccurredAt = cutoff,
                });
                failed.Add(id);
            }

            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return Result<SocialInterruptedSends>.Success(new SocialInterruptedSends { DraftIds = failed });
        }, ct);

    // ----- Reads and helpers -----

    private async Task<SocialAccount?> ReadAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct)
    {
        using var conn = await OpenAsync(ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<AccountReadRow>(new CommandDefinition(
            $"SELECT {AccountColumns} FROM geek_social.social_accounts WHERE id = @accountId AND tenant_id = @tenantId",
            new { accountId, tenantId }, cancellationToken: ct)).ConfigureAwait(false);
        return row?.ToModel();
    }

    private async Task<ReplyDraft?> ReadDraftAsync(Guid tenantId, Guid draftId, CancellationToken ct)
    {
        using var conn = await OpenAsync(ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<DraftReadRow>(new CommandDefinition(
            $"SELECT {DraftColumns} FROM geek_social.reply_drafts WHERE id = @draftId AND tenant_id = @tenantId",
            new { draftId, tenantId }, cancellationToken: ct)).ConfigureAwait(false);
        return row?.ToModel();
    }

    private async Task<EngagementEvent?> ReadEventAsync(Guid tenantId, Guid eventId, CancellationToken ct)
    {
        using var conn = await OpenAsync(ct).ConfigureAwait(false);
        return await conn.QuerySingleOrDefaultAsync<EngagementEvent>(new CommandDefinition(
            $"{EventSelect} WHERE e.id = @eventId AND e.tenant_id = @tenantId", new { eventId, tenantId, now = Now() }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task<IDbConnection> OpenAsync(CancellationToken ct)
    {
        var connection = _connections.CreateConnection();
        try
        {
            if (connection is NpgsqlConnection npgsql)
                await npgsql.OpenAsync(ct).ConfigureAwait(false);
            else
                connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    private static int ClampLimit(int limit) => limit <= 0 ? DefaultListLimit : Math.Min(limit, MaxListLimit);

    /// <summary>The token's shape, or null when it is acceptable: AES-GCM output has a 12-byte nonce and a 16-byte tag.</summary>
    private static string? TokenProblem(SocialEncryptedToken? token)
    {
        if (token is null || token.Cipher.Length == 0) return "A token is required.";
        if (token.Iv.Length != 12) return "The token's nonce must be 12 bytes.";
        if (token.Tag.Length != 16) return "The token's tag must be 16 bytes.";
        return null;
    }

    private static void ApplyToken(SocialAccountRow row, SocialEncryptedToken token)
    {
        row.TokenCipher = token.Cipher;
        row.TokenIv = token.Iv;
        row.TokenTag = token.Tag;
        row.TokenExpiresAt = token.ExpiresAt is { } expires ? SocialTime.Normalize(expires) : null;
    }

    private static Result<T> Invalid<T>(string message) => Result<T>.Failure(message, SocialFailureCodes.InvalidRequest);

    private static Result<T> NotFound<T>(string message) => Result<T>.Failure(message, SocialFailureCodes.NotFound);

    private static Result<T> Conflict<T>(string message) => Result<T>.Failure(message, SocialFailureCodes.Conflict);

    /// <summary>
    /// Runs one store operation and turns what the database can throw into a failed Result. A lost race
    /// and a unique-key refusal are conflicts the caller reads; anything else is logged by operation
    /// name, with the exception and never a row's content, and answered as an unavailable store.
    /// </summary>
    private async Task<Result<T>> GuardAsync<T>(string operation, Func<Task<Result<T>>> body, CancellationToken ct)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (DbUpdateConcurrencyException)
        {
            // A refused save leaves its rows queued in the context; cleared, so the next operation on this store never retries them.
            _db.ChangeTracker.Clear();
            return Conflict<T>("The record changed while it was being saved. Read it again.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            _db.ChangeTracker.Clear();
            return Conflict<T>("The store already holds that record.");
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogError(ex, "GeekSocial store failed while trying to {Operation}.", operation);
            return Result<T>.Failure("The social store failed.", SocialFailureCodes.StoreUnavailable);
        }
    }

    private static SocialTenant ToTenant(SocialTenantRow row) => new()
    {
        Id = row.Id,
        OwnerUserId = row.OwnerUserId,
        Name = row.Name,
        AiConsentAcceptedAt = row.AiConsentAcceptedAt,
        CreatedAt = row.CreatedAt,
    };

    private static BusinessConnection ToBusinessConnection(BusinessConnectionRow row) => new()
    {
        Id = row.Id,
        TenantId = row.TenantId,
        Platform = row.Platform,
        BusinessId = row.BusinessId,
        Status = row.Status,
        TokenExpiresAt = row.TokenExpiresAt,
        ConnectedAt = row.ConnectedAt,
    };

    private static BusinessAsset ToBusinessAsset(BusinessAssetRow row) => new()
    {
        Id = row.Id,
        TenantId = row.TenantId,
        BusinessConnectionId = row.BusinessConnectionId,
        Kind = row.Kind,
        PlatformAssetId = row.PlatformAssetId,
        DisplayName = row.DisplayName,
        Relation = row.Relation,
        ListedAt = row.ListedAt,
    };

    private static SocialAccount ToAccount(SocialAccountRow row) => new()
    {
        Id = row.Id,
        TenantId = row.TenantId,
        Platform = row.Platform,
        PlatformAccountId = row.PlatformAccountId,
        DisplayName = row.DisplayName,
        Status = row.Status,
        SendsDisabled = row.SendsDisabled,
        TokenExpiresAt = row.TokenExpiresAt,
        ConnectedAt = row.ConnectedAt,
    };

    private static SocialPost ToPost(SocialPostRow row) => new()
    {
        Id = row.Id,
        AccountId = row.AccountId,
        Platform = row.Platform,
        PlatformPostId = row.PlatformPostId,
        Kind = row.Kind,
        Text = row.Text,
        LinkUrl = row.LinkUrl,
        ImageUrl = row.ImageUrl,
        ScheduledFor = row.ScheduledFor,
        PublishedAt = row.PublishedAt,
        CreatedAt = row.CreatedAt,
    };

    private static ReplyDraft ToDraft(ReplyDraftRow row) => new()
    {
        Id = row.Id,
        TenantId = row.TenantId,
        AccountId = row.AccountId,
        EngagementEventId = row.EngagementEventId,
        Platform = row.Platform,
        Category = row.Category,
        DraftText = row.DraftText,
        NeedsHumanReason = row.NeedsHumanReason,
        ReviewRefusal = row.ReviewRefusal?.ToList(),
        Status = row.Status,
        SentPlatformCommentId = row.SentPlatformCommentId,
        FailureCode = row.FailureCode,
        CreatedAt = row.CreatedAt,
        DecidedAt = row.DecidedAt,
        SendingStartedAt = row.SendingStartedAt,
    };

    private static ActionAudit ToAudit(ActionAuditRow row) => new()
    {
        Id = row.Id,
        AccountId = row.AccountId,
        Platform = row.Platform,
        Action = row.Action,
        Outcome = row.Outcome,
        PlatformObjectId = row.PlatformObjectId,
        ReplyDraftId = row.ReplyDraftId,
        FailureCode = row.FailureCode,
        FailureDetail = row.FailureDetail,
        ActorUserId = row.ActorUserId,
        OccurredAt = row.OccurredAt,
    };

    /// <summary>A held post as Dapper reads it; its targets are read separately and attached.</summary>
    private sealed class HeldPostReadRow
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public string ActorUserId { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string? ImageUrl { get; set; }
        public string? VideoUrl { get; set; }
        public string? LinkUrl { get; set; }
        public string? LinkTitle { get; set; }
        public string? LinkDescription { get; set; }
        public string? ApprovedLink { get; set; }
        public DateTime PublishAt { get; set; }
        public string Status { get; set; } = string.Empty;
        public DateTime? ClaimedAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? FinishedAt { get; set; }

        public HeldPost ToModel(IReadOnlyList<HeldPostTarget> targets) => new()
        {
            Id = Id,
            TenantId = TenantId,
            ActorUserId = ActorUserId,
            Text = Text,
            ImageUrl = ImageUrl,
            VideoUrl = VideoUrl,
            LinkUrl = LinkUrl,
            LinkTitle = LinkTitle,
            LinkDescription = LinkDescription,
            ApprovedLink = ApprovedLink,
            PublishAt = PublishAt,
            Status = Status,
            ClaimedAt = ClaimedAt,
            CreatedAt = CreatedAt,
            FinishedAt = FinishedAt,
            Targets = targets,
        };
    }

    /// <summary>An account as Dapper reads it.</summary>
    private sealed class AccountReadRow
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public string Platform { get; set; } = string.Empty;
        public string PlatformAccountId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public bool SendsDisabled { get; set; }
        public DateTime? TokenExpiresAt { get; set; }
        public DateTime ConnectedAt { get; set; }

        public SocialAccount ToModel() => new()
        {
            Id = Id,
            TenantId = TenantId,
            Platform = Platform,
            PlatformAccountId = PlatformAccountId,
            DisplayName = DisplayName,
            Status = Status,
            SendsDisabled = SendsDisabled,
            TokenExpiresAt = TokenExpiresAt,
            ConnectedAt = ConnectedAt,
        };
    }

    /// <summary>A draft as Dapper reads it: Postgres gives text[] as string[].</summary>
    private sealed class DraftReadRow
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public Guid AccountId { get; set; }
        public Guid EngagementEventId { get; set; }
        public string Platform { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string DraftText { get; set; } = string.Empty;
        public string? NeedsHumanReason { get; set; }
        public string[]? ReviewRefusal { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? SentPlatformCommentId { get; set; }
        public string? FailureCode { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? DecidedAt { get; set; }
        public DateTime? SendingStartedAt { get; set; }

        public ReplyDraft ToModel() => new()
        {
            Id = Id,
            TenantId = TenantId,
            AccountId = AccountId,
            EngagementEventId = EngagementEventId,
            Platform = Platform,
            Category = Category,
            DraftText = DraftText,
            NeedsHumanReason = NeedsHumanReason,
            ReviewRefusal = ReviewRefusal?.ToList(),
            Status = Status,
            SentPlatformCommentId = SentPlatformCommentId,
            FailureCode = FailureCode,
            CreatedAt = CreatedAt,
            DecidedAt = DecidedAt,
            SendingStartedAt = SendingStartedAt,
        };
    }

    private sealed class CredentialReadRow
    {
        public Guid Id { get; set; }
        public byte[] TokenCipher { get; set; } = Array.Empty<byte>();
        public byte[] TokenIv { get; set; } = Array.Empty<byte>();
        public byte[] TokenTag { get; set; } = Array.Empty<byte>();
        public DateTime? TokenExpiresAt { get; set; }
    }
}
