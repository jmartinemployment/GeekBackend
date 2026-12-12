-- 0177: costs for the margin line (blueprint Sprint 4.5).
--
-- A menu item may carry its unit cost; a saved line snapshots it, as it does the price, so the margin of a job does not move when the
-- catalog cost changes. Costs are staff-only: no client paper, page or storefront carries them.

ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS unit_cost_cents integer NULL;
ALTER TABLE geek_catering.catering_items DROP CONSTRAINT IF EXISTS ck_catering_items_unit_cost;
ALTER TABLE geek_catering.catering_items ADD CONSTRAINT ck_catering_items_unit_cost CHECK (unit_cost_cents IS NULL OR unit_cost_cents >= 0);
ALTER TABLE geek_catering.fulfillment_lines ADD COLUMN IF NOT EXISTS unit_cost_cents integer NULL;
ALTER TABLE geek_catering.proposal_lines ADD COLUMN IF NOT EXISTS unit_cost_cents integer NULL;
