using Npgsql;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// Applies the geek_catering scripts once per test run, in order, as GeekRepository's runner does in production. They are not
/// re-runnable after 0148: 0103's seed location has no business_id, and Postgres refuses the NULL before ON CONFLICT is considered,
/// so every catering test class shares this one application, and each script is recorded in schema_migrations (as
/// SqlMigrationTestHelper records it) so neither applies a script the other already has.
/// </summary>
internal static class CateringTestSchema
{
    private static readonly string[] Scripts =
    [
        "0103_geek_catering_schema.sql", "0104_geek_catering_jobs.sql", "0106_geek_catering_proposal_links.sql",
        "0107_geek_catering_documents.sql", "0108_geek_catering_production.sql", "0111_geek_catering_location_settings.sql",
        "0112_geek_catering_delivery_fee.sql", "0120_geek_catering_account_go_links.sql", "0148_geek_catering_tenancy.sql",
        "0149_geek_catering_hosts.sql", "0150_geek_catering_scheduled_jobs.sql", "0151_geek_catering_files.sql", "0152_geek_catering_location_time_zone.sql", "0154_geek_catering_clock_rules.sql", "0155_geek_catering_delivered_completed.sql", "0156_geek_catering_zone_postal_codes.sql", "0157_geek_catering_demo_clock_rules.sql", "0158_geek_catering_quote_requests.sql", "0159_geek_catering_proposal_money_terms.sql", "0160_geek_catering_demo_caterer.sql", "0161_geek_catering_accounting_link.sql", "0162_geek_catering_accounting_default_tax.sql", "0163_geek_catering_books_events.sql", "0164_geek_catering_customers_from_books.sql", "0165_geek_catering_payments_in_books.sql", "0166_geek_catering_notifications.sql", "0167_geek_catering_contacts_per_customer.sql", "0168_geek_catering_item_fields.sql", "0169_geek_catering_line_editor.sql", "0170_geek_catering_event_notes.sql", "0171_geek_catering_phone_order.sql", "0172_geek_catering_revision_author.sql", "0173_geek_catering_booking_parts.sql", "0174_geek_catering_charges.sql", "0175_geek_catering_taxes_from_books.sql", "0176_geek_catering_payment_schedule.sql", "0177_geek_catering_costs.sql", "0178_geek_catering_default_charges.sql", "0179_geek_catering_booking_invoices.sql", "0180_geek_catering_geek_pos.sql", "0181_geek_catering_pos_payments.sql", "0182_geek_catering_email.sql", "0183_geek_catering_ordering.sql", "0184_geek_catering_choice_groups.sql", "0185_geek_catering_storefront_checkout.sql", "0186_geek_catering_special_menus.sql", "0188_geek_catering_proposal_page.sql", "0189_geek_catering_quote_pipeline.sql", "0190_geek_catering_calendar_rooms_papers.sql", "0191_geek_catering_kitchen_delivery.sql", "0192_geek_catering_repeat_business.sql", "0193_geek_catering_clients.sql",
    ];

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool _applied;

    public static async Task ApplyAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (_applied) return;
            var sqlDir = Path.Combine(AppContext.BaseDirectory, "Migrations", "Sql");
            await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
            await conn.OpenAsync();
            // One script runner at a time across test classes running in parallel, released before the connection goes back to the pool.
            await using var scriptLock = await SqlMigrationTestHelper.LockAsync(conn);
            // The same ledger SqlMigrationTestHelper keeps, so a script either of them applied is never run again.
            await using (var create = new NpgsqlCommand("""
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    id SERIAL PRIMARY KEY,
                    script_name TEXT NOT NULL UNIQUE,
                    applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW())
                """, conn))
                await create.ExecuteNonQueryAsync();
            foreach (var script in Scripts)
            {
                await using var tx = await conn.BeginTransactionAsync();
                await using (var seen = new NpgsqlCommand("SELECT 1 FROM schema_migrations WHERE script_name = @n", conn, tx))
                {
                    seen.Parameters.AddWithValue("n", script);
                    if (await seen.ExecuteScalarAsync() is not null) continue;
                }
                await using (var run = new NpgsqlCommand(await File.ReadAllTextAsync(Path.Combine(sqlDir, script)), conn, tx))
                    await run.ExecuteNonQueryAsync();
                await using (var mark = new NpgsqlCommand("INSERT INTO schema_migrations (script_name) VALUES (@n)", conn, tx))
                {
                    mark.Parameters.AddWithValue("n", script);
                    await mark.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
            }
            _applied = true;
        }
        finally
        {
            Gate.Release();
        }
    }
}
