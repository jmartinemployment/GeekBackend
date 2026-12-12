-- 0169: the line editor (blueprint Sprint 2.4).
--
-- A line keeps its status (included in the total, optional for the client to add, or internal to the kitchen), an optional section, a
-- note for the client and one for the kitchen, and whether its quantity follows the guest count. A per-person line follows the guest
-- count until someone types its quantity; then it keeps that quantity when guests change. Only included lines are in the total.

DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY['fulfillment_lines', 'proposal_lines']
    LOOP
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS follows_guests boolean NOT NULL DEFAULT false', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS status text NOT NULL DEFAULT ''included''', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS section text NULL', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS client_note text NULL', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I ADD COLUMN IF NOT EXISTS kitchen_note text NULL', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I DROP CONSTRAINT IF EXISTS %I', tbl, 'ck_' || tbl || '_status');
        EXECUTE format('ALTER TABLE geek_catering.%I ADD CONSTRAINT %I CHECK (status IN (''included'', ''optional'', ''internal''))', tbl, 'ck_' || tbl || '_status');
        EXECUTE format('ALTER TABLE geek_catering.%I DROP CONSTRAINT IF EXISTS %I', tbl, 'ck_' || tbl || '_text');
        EXECUTE format(
            'ALTER TABLE geek_catering.%I ADD CONSTRAINT %I CHECK ((section IS NULL OR length(section) BETWEEN 1 AND 80) '
            'AND (client_note IS NULL OR length(client_note) BETWEEN 1 AND 500) AND (kitchen_note IS NULL OR length(kitchen_note) BETWEEN 1 AND 500))',
            tbl, 'ck_' || tbl || '_text');
        -- Every per-person line saved before this followed the guest count.
        EXECUTE format('UPDATE geek_catering.%I SET follows_guests = true WHERE pricing_mode = ''per_person'' AND NOT follows_guests', tbl);
    END LOOP;
END
$$;
