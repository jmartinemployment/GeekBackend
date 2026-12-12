-- 0159: the proposal link shows money and terms (blueprint Sprint 1.6).
--
-- A proposal version keeps its delivery zone. The first time it is sent, it also keeps the delivery fee, the location's tax rate
-- and the business's terms and cancellation text as they were then, with the time it was sent; the client always sees and accepts
-- exactly that, and a later change in Settings applies only to versions sent afterwards. Line prices were already kept on the version.
-- The business keeps its terms and cancellation text (Settings › Papers).

ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS proposal_terms text NULL;
ALTER TABLE geek_catering.businesses DROP CONSTRAINT IF EXISTS ck_businesses_proposal_terms;
ALTER TABLE geek_catering.businesses ADD CONSTRAINT ck_businesses_proposal_terms
    CHECK (proposal_terms IS NULL OR length(proposal_terms) BETWEEN 1 AND 20000);

ALTER TABLE geek_catering.proposal_versions ADD COLUMN IF NOT EXISTS delivery_zone_id uuid NULL REFERENCES geek_catering.delivery_zones (id);
ALTER TABLE geek_catering.proposal_versions ADD COLUMN IF NOT EXISTS delivery_fee_cents integer NULL;
ALTER TABLE geek_catering.proposal_versions ADD COLUMN IF NOT EXISTS tax_rate_ppm integer NULL;
ALTER TABLE geek_catering.proposal_versions ADD COLUMN IF NOT EXISTS terms text NULL;
ALTER TABLE geek_catering.proposal_versions ADD COLUMN IF NOT EXISTS sent_at timestamptz NULL;
ALTER TABLE geek_catering.proposal_versions DROP CONSTRAINT IF EXISTS ck_proposal_versions_delivery_fee;
ALTER TABLE geek_catering.proposal_versions ADD CONSTRAINT ck_proposal_versions_delivery_fee
    CHECK (delivery_fee_cents IS NULL OR delivery_fee_cents >= 0);
ALTER TABLE geek_catering.proposal_versions DROP CONSTRAINT IF EXISTS ck_proposal_versions_tax_rate;
ALTER TABLE geek_catering.proposal_versions ADD CONSTRAINT ck_proposal_versions_tax_rate
    CHECK (tax_rate_ppm IS NULL OR tax_rate_ppm BETWEEN 0 AND 1000000);
-- What was frozen at Send is frozen together: a sent version has its fee; an unsent one has nothing frozen.
ALTER TABLE geek_catering.proposal_versions DROP CONSTRAINT IF EXISTS ck_proposal_versions_frozen;
ALTER TABLE geek_catering.proposal_versions ADD CONSTRAINT ck_proposal_versions_frozen
    CHECK ((sent_at IS NULL AND delivery_fee_cents IS NULL AND tax_rate_ppm IS NULL AND terms IS NULL)
        OR (sent_at IS NOT NULL AND delivery_fee_cents IS NOT NULL)) NOT VALID;

-- Sample terms for the demo business, so its proposal links show them out of the box.
UPDATE geek_catering.businesses
SET proposal_terms = 'A 50% deposit confirms the date. The balance is due on delivery. Final guest count is due 72 hours before the event; '
    || 'it may go up but not down after that. Cancel 7 or more days ahead for a full refund of the deposit, 3 to 6 days ahead for half; '
    || 'with less than 72 hours the deposit is kept.'
WHERE id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11' AND proposal_terms IS NULL;
