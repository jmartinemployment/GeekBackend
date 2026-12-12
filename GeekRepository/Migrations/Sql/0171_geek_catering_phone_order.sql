-- 0171: the new phone order (blueprint Sprint 2.6).
--
-- A location may cap its jobs per day as well as its guests (the capacity meter shows both; null is no cap). A staff order that
-- continues past a warning (lead time, a cap, outside a zone, under a zone minimum) keeps the reason with revision 1.

ALTER TABLE geek_catering.locations ADD COLUMN IF NOT EXISTS daily_job_cap integer NULL;
ALTER TABLE geek_catering.locations DROP CONSTRAINT IF EXISTS ck_locations_daily_job_cap;
ALTER TABLE geek_catering.locations ADD CONSTRAINT ck_locations_daily_job_cap CHECK (daily_job_cap IS NULL OR daily_job_cap > 0);

ALTER TABLE geek_catering.fulfillment_revisions ADD COLUMN IF NOT EXISTS override_reason text NULL;
ALTER TABLE geek_catering.fulfillment_revisions DROP CONSTRAINT IF EXISTS ck_fulfillment_revisions_override_reason;
ALTER TABLE geek_catering.fulfillment_revisions ADD CONSTRAINT ck_fulfillment_revisions_override_reason
    CHECK (override_reason IS NULL OR length(override_reason) BETWEEN 1 AND 500);
