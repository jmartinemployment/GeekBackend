-- 0170: notes by destination and dietary needs (blueprint Sprint 2.5).
--
-- dietary_notes stays the kitchen note (kitchen sheet and labels). client_note prints on the proposal and invoice, driver_note (driver
-- and setup) on the driver sheet, and internal_note prints nowhere. dietary_needs is a list of {guests, need, allergen}.

DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY['fulfillments', 'proposal_versions']
    LOOP
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS client_note text NULL', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS driver_note text NULL', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS internal_note text NULL', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS dietary_needs jsonb NOT NULL DEFAULT ''[]''::jsonb', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I DROP CONSTRAINT IF EXISTS %I', tbl, 'ck_' || tbl || '_notes');
        EXECUTE format(
            'ALTER TABLE geek_catering.%I ADD CONSTRAINT %I CHECK ((client_note IS NULL OR length(client_note) BETWEEN 1 AND 2000) '
            'AND (driver_note IS NULL OR length(driver_note) BETWEEN 1 AND 2000) AND (internal_note IS NULL OR length(internal_note) BETWEEN 1 AND 2000) '
            'AND jsonb_typeof(dietary_needs) = ''array'')',
            tbl, 'ck_' || tbl || '_notes');
    END LOOP;
END
$$;
