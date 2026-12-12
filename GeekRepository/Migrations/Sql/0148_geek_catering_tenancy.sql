-- 0148: Geek-Cater becomes multi-tenant (blueprint Track P1.1).
--
-- A business is the tenant. Every geek_catering table carries business_id, and Postgres row-level
-- security keeps a business to its own rows even when a query forgets the EF Core filter.
--
-- Isolation uses the same pattern as Geek-CRM (0059): a NOLOGIN role that is neither superuser nor
-- BYPASSRLS. CateringTenantConnectionInterceptor runs SET ROLE geek_catering_app and
-- set_config('app.business_id', ..) when a connection opens and resets both before it returns to the
-- pool, so the setting never reaches another request. FORCE ROW LEVEL SECURITY covers the table
-- owner too. No setting means no rows: current_setting(.., true) is NULL and the comparison is never true.
--
-- Every row that exists today belongs to the demo business below. Later scripts that touch these
-- tables must set app.business_id first or run before this script's FORCE takes effect.

CREATE TABLE IF NOT EXISTS geek_catering.businesses (
    id               uuid PRIMARY KEY,
    name             text NOT NULL,
    slug             text NOT NULL,
    logo_key         text NULL,
    reply_to_email   text NULL,
    brand            jsonb NOT NULL DEFAULT '{}'::jsonb,
    created_at       timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_businesses_slug UNIQUE (slug),
    CONSTRAINT ck_businesses_slug CHECK (slug ~ '^[a-z0-9]([a-z0-9-]{0,40}[a-z0-9])?$')
);

-- The demo caterer. An ordinary business that holds the seed menu, not a special case in code.
INSERT INTO geek_catering.businesses (id, name, slug)
VALUES ('c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11', 'Demo Catering Co.', 'demo')
ON CONFLICT (id) DO NOTHING;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'geek_catering_app') THEN
        CREATE ROLE geek_catering_app NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOINHERIT;
    END IF;
END
$$;

GRANT geek_catering_app TO CURRENT_USER;
GRANT USAGE ON SCHEMA geek_catering TO geek_catering_app;

DO $$
DECLARE
    demo constant uuid := 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11';
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY[
        'locations', 'delivery_zones', 'catering_items', 'accounts', 'contacts', 'account_contacts',
        'bookings', 'leads', 'proposal_versions', 'proposal_lines', 'fulfillments', 'fulfillment_lines',
        'fulfillment_revisions', 'proposal_links', 'payments', 'documents', 'stations', 'recipes',
        'prep_items', 'delivery_proofs', 'account_go_documents']
    LOOP
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS business_id uuid', tbl);
        EXECUTE format('UPDATE geek_catering.%I SET business_id = %L WHERE business_id IS NULL', tbl, demo);
        EXECUTE format('ALTER TABLE geek_catering.%I ALTER COLUMN business_id SET NOT NULL', tbl);
        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_' || tbl || '_business') THEN
            EXECUTE format(
                'ALTER TABLE geek_catering.%I ADD CONSTRAINT %I FOREIGN KEY (business_id) REFERENCES geek_catering.businesses (id)',
                tbl, 'fk_' || tbl || '_business');
        END IF;
        EXECUTE format('CREATE INDEX IF NOT EXISTS %I ON geek_catering.%I (business_id)', 'ix_' || tbl || '_business_id', tbl);

        EXECUTE format('ALTER TABLE geek_catering.%I ENABLE ROW LEVEL SECURITY', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I FORCE ROW LEVEL SECURITY', tbl);
        EXECUTE format('DROP POLICY IF EXISTS tenant_isolation ON geek_catering.%I', tbl);
        EXECUTE format(
            'CREATE POLICY tenant_isolation ON geek_catering.%I '
            'USING (business_id = nullif(current_setting(''app.business_id'', true), '''')::uuid) '
            'WITH CHECK (business_id = nullif(current_setting(''app.business_id'', true), '''')::uuid)',
            tbl);
        EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.%I TO geek_catering_app', tbl);
    END LOOP;
END
$$;

-- The businesses table is read to resolve a host or a membership and written by provisioning, before
-- any tenant is known, so it has no policy. It holds no customer data.
GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.businesses TO geek_catering_app;

ALTER DEFAULT PRIVILEGES IN SCHEMA geek_catering GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO geek_catering_app;

-- A business's delivery-zone names and station names were unique per location, and a location belongs to one
-- business, so they are already unique per business. Job and quote numbers, and special-menu slugs, arrive in
-- later sprints and are created unique on (business_id, ..) with a per-business counter.
