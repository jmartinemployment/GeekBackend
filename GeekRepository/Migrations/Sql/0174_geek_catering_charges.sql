-- 0174: charges on the job and the proposal version (blueprint Sprint 4.1).
--
-- jsonb {serviceCharge, gratuity, discount, fees}: a service charge (percent, label, taxed or not), a gratuity (percent, separately
-- stated, taxed or not, paid to staff), a discount (percent or amount, before tax) and any number of fixed fees. Empty charges nothing.

ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS charges jsonb NOT NULL DEFAULT '{}'::jsonb;
ALTER TABLE geek_catering.proposal_versions ADD COLUMN IF NOT EXISTS charges jsonb NOT NULL DEFAULT '{}'::jsonb;
ALTER TABLE geek_catering.fulfillments DROP CONSTRAINT IF EXISTS ck_fulfillments_charges;
ALTER TABLE geek_catering.fulfillments ADD CONSTRAINT ck_fulfillments_charges CHECK (jsonb_typeof(charges) = 'object');
ALTER TABLE geek_catering.proposal_versions DROP CONSTRAINT IF EXISTS ck_proposal_versions_charges;
ALTER TABLE geek_catering.proposal_versions ADD CONSTRAINT ck_proposal_versions_charges CHECK (jsonb_typeof(charges) = 'object');
