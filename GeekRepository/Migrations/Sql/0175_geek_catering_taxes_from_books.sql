-- 0175: tax from Geek-Accounting (blueprint Sprint 4.2).
--
-- Catering keeps no rates of its own. books_taxes is the event-fed copy of the business's Geek-Accounting taxes (tax.changed, seeded
-- when the business connects or opens Settings › Tax). tax_categories maps each catering tax category (an item's category, and the
-- fixed default, service_charge, gratuity, fees and delivery) to a Geek-Accounting tax, or to none (a null tax). A saved line keeps
-- the tax id and rate it was saved with, and a job keeps its charges' taxes the same way, so a rate change (a new tax in
-- Geek-Accounting, P2.6) leaves earlier jobs as they were. The location's tax_rate_ppm is retired: lines saved before this take its
-- rate and the business's default tax, so they keep the tax they were charged.

CREATE TABLE IF NOT EXISTS geek_catering.books_taxes (
    business_id         uuid NOT NULL REFERENCES geek_catering.businesses (id),
    tax_id              text NOT NULL,
    name                text NOT NULL,
    rate                numeric(9, 4) NOT NULL,
    is_active           boolean NOT NULL DEFAULT true,
    effective_from      date NULL,
    retired_from        date NULL,
    replaced_by_tax_id  text NULL,
    sequence            bigint NOT NULL DEFAULT 0,
    updated_at          timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_books_taxes PRIMARY KEY (business_id, tax_id),
    CONSTRAINT ck_books_taxes_rate CHECK (rate >= 0 AND rate <= 100)
);

CREATE TABLE IF NOT EXISTS geek_catering.tax_categories (
    business_id        uuid NOT NULL REFERENCES geek_catering.businesses (id),
    category           text NOT NULL,
    account_go_tax_id  text NULL,
    updated_at         timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_tax_categories PRIMARY KEY (business_id, category),
    CONSTRAINT ck_tax_categories_category CHECK (length(btrim(category)) BETWEEN 1 AND 50)
);

DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY['books_taxes', 'tax_categories']
    LOOP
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

    FOREACH tbl IN ARRAY ARRAY['fulfillment_lines', 'proposal_lines']
    LOOP
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS account_go_tax_id text NULL', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS tax_rate numeric(9, 4) NOT NULL DEFAULT 0', tbl);
    END LOOP;
    FOREACH tbl IN ARRAY ARRAY['fulfillments', 'proposal_versions']
    LOOP
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS charge_taxes jsonb NOT NULL DEFAULT ''{}''::jsonb', tbl);
    END LOOP;
END
$$;

-- Lines saved before this keep the tax they were charged: the location's rate, under the business's default tax. Row security limits
-- every geek_catering table to the business named in app.business_id (0148), so the backfill names each business in turn.
DO $$
DECLARE
    b record;
BEGIN
    FOR b IN SELECT id, account_go_default_tax_id FROM geek_catering.businesses
    LOOP
        PERFORM set_config('app.business_id', b.id::text, true);
        UPDATE geek_catering.fulfillment_lines AS fl
           SET tax_rate = l.tax_rate_ppm / 10000.0, account_go_tax_id = b.account_go_default_tax_id
          FROM geek_catering.fulfillments AS f
          JOIN geek_catering.locations AS l ON l.id = f.location_id
         WHERE fl.fulfillment_id = f.id AND fl.business_id = b.id AND fl.tax_rate = 0 AND fl.account_go_tax_id IS NULL
           AND l.tax_rate_ppm IS NOT NULL AND l.tax_rate_ppm > 0;
        UPDATE geek_catering.proposal_lines AS pl
           SET tax_rate = l.tax_rate_ppm / 10000.0, account_go_tax_id = b.account_go_default_tax_id
          FROM geek_catering.proposal_versions AS v
          JOIN geek_catering.bookings AS bk ON bk.id = v.booking_id
          JOIN geek_catering.locations AS l ON l.id = bk.location_id
         WHERE pl.proposal_version_id = v.id AND pl.business_id = b.id AND pl.tax_rate = 0 AND pl.account_go_tax_id IS NULL
           AND l.tax_rate_ppm IS NOT NULL AND l.tax_rate_ppm > 0;
    END LOOP;
    PERFORM set_config('app.business_id', '', true);
END
$$;
