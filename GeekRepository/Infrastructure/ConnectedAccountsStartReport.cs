using Dapper;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Infrastructure;

/// <summary>
/// One line in GeekRepository's log at its start counting the connected accounts, so a page that shows none can be told apart from a
/// store that holds none (8 Dec 2026: every Accounts panel on Geek-Social-v2 said "No ... is connected"). It counts Geek-Social-v2's
/// store (geek_publishing.social_accounts, demo connections left out), how many workspaces hold them, how many the operator's workspace
/// holds, and the accounts still in GeekSocial's first store (geek_social), which Geek-Social-v2 never read and no migration copied.
/// Then one line per GeekOAuth user holding accounts in either store (and the operator), by user id, so accounts kept under another
/// sign-in than the one in use show. Counts and ids only, never a name or a token. It reads and never writes, runs once after the start
/// (and so after SqlMigrationRunner), and a failure is only a warning: it never stops or delays the start.
/// </summary>
public sealed class ConnectedAccountsStartReport(
    IDbConnectionFactory db, IHostApplicationLifetime lifetime, ILogger<ConnectedAccountsStartReport> logger) : BackgroundService
{
    internal const string CountsSql = """
        SELECT
            (SELECT count(*) FROM geek_publishing.social_accounts WHERE NOT demo) AS Accounts,
            (SELECT count(*) FROM geek_publishing.social_accounts WHERE NOT demo AND status <> 'connected') AS NeedReconnecting,
            (SELECT count(DISTINCT workspace_id) FROM geek_publishing.social_accounts WHERE NOT demo) AS WorkspacesWithAccounts,
            (SELECT count(*) FROM geek_workspaces.workspaces WHERE NOT demo) AS Workspaces,
            (SELECT count(*) FROM geek_workspaces.workspaces WHERE NOT demo AND operator_since IS NOT NULL) AS OperatorWorkspaces,
            (SELECT count(*)
               FROM geek_publishing.social_accounts a
               JOIN geek_workspaces.workspaces w ON w.id = a.workspace_id
              WHERE NOT a.demo AND NOT w.demo AND w.operator_since IS NOT NULL) AS OperatorAccounts,
            to_regclass('geek_social.social_accounts') IS NOT NULL AS HasFirstStoreAccounts,
            to_regclass('geek_social.business_connections') IS NOT NULL AS HasFirstStoreBusinesses,
            to_regclass('geek_social.tenants') IS NOT NULL AS HasFirstStoreTenants;
        """;

    /// <summary>
    /// Per GeekOAuth user (the token's subject, which both stores key their owner by): whether they have a Geek-Social-v2 workspace and
    /// it is the operator's, and how many accounts each store holds for them. Only users holding accounts, or the operator; never the
    /// demo. So the log shows whether the accounts sit under another sign-in than the one in use. <c>{FirstStore}</c> is GeekSocial's
    /// first store's per-user counts, or an empty set where that store does not exist.
    /// </summary>
    internal const string OwnersSql = """
        WITH v2 AS (
            SELECT w.owner_user_id AS owner_id,
                   bool_or(w.operator_since IS NOT NULL) AS is_operator,
                   bool_or(w.demo) AS is_demo,
                   count(a.id) FILTER (WHERE NOT a.demo) AS account_count
              FROM geek_workspaces.workspaces w
              LEFT JOIN geek_publishing.social_accounts a ON a.workspace_id = w.id
             GROUP BY w.owner_user_id
        ), v1 AS ({FirstStore})
        SELECT COALESCE(v2.owner_id, v1.owner_id) AS OwnerUserId,
               v2.owner_id IS NOT NULL AS HasWorkspace,
               COALESCE(v2.is_operator, false) AS Operator,
               COALESCE(v2.account_count, 0) AS Accounts,
               COALESCE(v1.account_count, 0) AS FirstStoreAccounts
          FROM v2
          FULL JOIN v1 ON v1.owner_id = v2.owner_id
         WHERE NOT COALESCE(v2.is_demo, false)
           AND (COALESCE(v2.account_count, 0) > 0 OR COALESCE(v1.account_count, 0) > 0 OR COALESCE(v2.is_operator, false))
         ORDER BY 1
         LIMIT 20;
        """;

    internal const string FirstStoreOwners = """
        SELECT t.owner_user_id AS owner_id, count(*) AS account_count
          FROM geek_social.social_accounts s
          JOIN geek_social.tenants t ON t.id = s.tenant_id
         GROUP BY t.owner_user_id
        """;

    internal const string NoFirstStoreOwners = "SELECT NULL::uuid AS owner_id, 0::bigint AS account_count WHERE false";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await WhenStartedAsync(stoppingToken).ConfigureAwait(false);
            await using var conn = await OpenAsync(db, stoppingToken).ConfigureAwait(false);
            var counts = await conn.QuerySingleAsync<Counts>(new CommandDefinition(CountsSql, cancellationToken: stoppingToken)).ConfigureAwait(false);

            // Each is counted only when its table exists, so a database without GeekSocial's first store still reports.
            var firstAccounts = counts.HasFirstStoreAccounts
                ? await conn.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM geek_social.social_accounts;", cancellationToken: stoppingToken)).ConfigureAwait(false)
                : (long?)null;
            var firstBusinesses = counts.HasFirstStoreBusinesses
                ? await conn.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM geek_social.business_connections;", cancellationToken: stoppingToken)).ConfigureAwait(false)
                : (long?)null;

            logger.LogInformation(
                "Connected accounts at GeekRepository's start: Geek-Social-v2's store (geek_publishing.social_accounts) holds {Accounts} "
                + "({NeedReconnecting} needing reconnecting) in {WorkspacesWithAccounts} of {Workspaces} workspaces; the operator's workspace "
                + "({OperatorWorkspaces} marked) holds {OperatorAccounts}. GeekSocial's first store, which Geek-Social-v2 does not read, holds "
                + "{FirstStoreAccounts} accounts (geek_social.social_accounts) and {FirstStoreBusinesses} business logins (geek_social.business_connections).",
                counts.Accounts, counts.NeedReconnecting, counts.WorkspacesWithAccounts, counts.Workspaces, counts.OperatorWorkspaces,
                counts.OperatorAccounts, firstAccounts?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "no table",
                firstBusinesses?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "no table");

            var firstStore = counts.HasFirstStoreAccounts && counts.HasFirstStoreTenants ? FirstStoreOwners : NoFirstStoreOwners;
            var owners = await conn.QueryAsync<Owner>(new CommandDefinition(
                OwnersSql.Replace("{FirstStore}", firstStore, StringComparison.Ordinal), cancellationToken: stoppingToken)).ConfigureAwait(false);
            foreach (var owner in owners)
            {
                logger.LogInformation(
                    "Connected accounts of GeekOAuth user {OwnerUserId}: Geek-Social-v2 workspace {HasWorkspace}, the operator's {Operator}; "
                    + "{Accounts} in Geek-Social-v2's store, {FirstStoreAccounts} in GeekSocial's first store.",
                    owner.OwnerUserId, owner.HasWorkspace, owner.Operator, owner.Accounts, owner.FirstStoreAccounts);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopped before it ran: nothing to report.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The connected accounts could not be counted at GeekRepository's start. Nothing else is affected.");
        }
    }

    /// <summary>Waits for the host's start, so the counts are read once every migration has run.</summary>
    private async Task WhenStartedAsync(CancellationToken stoppingToken)
    {
        if (lifetime.ApplicationStarted.IsCancellationRequested) return;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onStart = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        using var onStop = stoppingToken.Register(() => started.TrySetCanceled(stoppingToken));
        await started.Task.ConfigureAwait(false);
    }

    private sealed class Counts
    {
        public long Accounts { get; init; }
        public long NeedReconnecting { get; init; }
        public long WorkspacesWithAccounts { get; init; }
        public long Workspaces { get; init; }
        public long OperatorWorkspaces { get; init; }
        public long OperatorAccounts { get; init; }
        public bool HasFirstStoreAccounts { get; init; }
        public bool HasFirstStoreBusinesses { get; init; }
        public bool HasFirstStoreTenants { get; init; }
    }

    private sealed class Owner
    {
        public Guid OwnerUserId { get; init; }
        public bool HasWorkspace { get; init; }
        public bool Operator { get; init; }
        public long Accounts { get; init; }
        public long FirstStoreAccounts { get; init; }
    }
}
