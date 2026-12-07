using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// geek_publishing.account_rules over Dapper: the published defaults (no workspace) and each workspace's own rules in their place. A
/// workspace reads one rule per kind: its own when it has one, else the default.
/// </summary>
public sealed class AccountRuleRepository(IDbConnectionFactory db, ILogger<AccountRuleRepository> logger) : IAccountRuleStore
{
    internal const string Columns = """
        account_kind AS AccountKind,
        ad_width AS AdWidth,
        ad_height AS AdHeight,
        ad_format AS AdFormat,
        ad_logo AS AdLogo,
        logo_width AS LogoWidth,
        logo_height AS LogoHeight,
        logo_format AS LogoFormat,
        workspace_id IS NOT NULL AS Edited,
        updated_at AS UpdatedAt
        """;

    public async Task<Result<IReadOnlyList<AccountRule>>> ListRulesAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<AccountRule>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<RuleRow>(new CommandDefinition($"""
            SELECT DISTINCT ON (account_kind) {Columns}
              FROM geek_publishing.account_rules
             WHERE workspace_id = @workspaceId OR workspace_id IS NULL
             ORDER BY account_kind, workspace_id IS NULL;
            """, new { workspaceId }, cancellationToken: ct));
        IReadOnlyList<AccountRule> rules = rows.Select(row => row.ToModel()).ToList();
        return Result<IReadOnlyList<AccountRule>>.Success(rules);
    }

    public async Task<Result<AccountRule>> SetRuleAsync(Guid workspaceId, string accountKind, SetAccountRuleCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<AccountRule>("A workspace is required.");
        if (AccountRuleLimits.Problem(accountKind, command) is { } problem) return Invalid<AccountRule>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<RuleRow>(new CommandDefinition($"""
                INSERT INTO geek_publishing.account_rules
                    (workspace_id, account_kind, ad_width, ad_height, ad_format, ad_logo, logo_width, logo_height, logo_format)
                VALUES (@workspaceId, @accountKind, @AdWidth, @AdHeight, @AdFormat, @AdLogo, @LogoWidth, @LogoHeight, @LogoFormat)
                ON CONFLICT (COALESCE(workspace_id, '00000000-0000-0000-0000-000000000000'::uuid), account_kind) DO UPDATE
                   SET ad_width = EXCLUDED.ad_width, ad_height = EXCLUDED.ad_height, ad_format = EXCLUDED.ad_format,
                       ad_logo = EXCLUDED.ad_logo, logo_width = EXCLUDED.logo_width, logo_height = EXCLUDED.logo_height,
                       logo_format = EXCLUDED.logo_format, updated_at = now()
                RETURNING {Columns};
                """,
                new { workspaceId, accountKind, command.AdWidth, command.AdHeight, command.AdFormat, command.AdLogo, command.LogoWidth, command.LogoHeight, command.LogoFormat },
                cancellationToken: ct));
            logger.LogInformation("Workspace {WorkspaceId} set its rule for {AccountKind} accounts.", workspaceId, accountKind);
            return Result<AccountRule>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            logger.LogWarning("An account rule was refused: workspace {WorkspaceId} does not exist.", workspaceId);
            return NotFound<AccountRule>("No workspace has that id.");
        }
    }

    internal sealed class RuleRow
    {
        public string AccountKind { get; init; } = "";
        public int? AdWidth { get; init; }
        public int? AdHeight { get; init; }
        public string? AdFormat { get; init; }
        public string? AdLogo { get; init; }
        public int LogoWidth { get; init; }
        public int LogoHeight { get; init; }
        public string LogoFormat { get; init; } = "";
        public bool Edited { get; init; }
        public DateTime UpdatedAt { get; init; }

        public AccountRule ToModel() => new(AccountKind, AdWidth, AdHeight, AdFormat, AdLogo, LogoWidth, LogoHeight, LogoFormat, Edited, Utc(UpdatedAt));
    }
}
