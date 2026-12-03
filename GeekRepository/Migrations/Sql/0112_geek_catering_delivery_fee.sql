-- 0112: a fulfillment keeps the zone and the fee it was given.
--
-- The fee is copied when the order is saved. A later change to the zone does not rewrite this job.
-- A pickup stores no zone. A missing zone stores a zero fee. The fee is not invented.

ALTER TABLE geek_catering.fulfillments
    ADD COLUMN IF NOT EXISTS delivery_zone_id uuid NULL REFERENCES geek_catering.delivery_zones (id),
    ADD COLUMN IF NOT EXISTS delivery_fee_cents integer NOT NULL DEFAULT 0;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_fulfillments_delivery_fee' AND conrelid = 'geek_catering.fulfillments'::regclass
    ) THEN
        ALTER TABLE geek_catering.fulfillments
            ADD CONSTRAINT ck_fulfillments_delivery_fee CHECK (delivery_fee_cents >= 0);
    END IF;
END $$;
