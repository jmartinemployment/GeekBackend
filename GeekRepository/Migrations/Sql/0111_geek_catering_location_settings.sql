-- 0111: location tax, a daily guest cap, and named delivery zones.
--
-- A null tax rate is not a rate. Job money does not invent one.
-- A null daily guest cap is not a cap. The today view warns only when a cap is set and the day's guests exceed it.
-- A zone is a name, a minimum subtotal, and a fixed fee. It is not a map polygon.
-- The row version stays Postgres xmin. This script does not add that column.

ALTER TABLE geek_catering.locations
    ADD COLUMN IF NOT EXISTS tax_rate_ppm integer NULL,
    ADD COLUMN IF NOT EXISTS daily_guest_cap integer NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_locations_tax_rate' AND conrelid = 'geek_catering.locations'::regclass
    ) THEN
        ALTER TABLE geek_catering.locations
            ADD CONSTRAINT ck_locations_tax_rate
            CHECK (tax_rate_ppm IS NULL OR (tax_rate_ppm >= 0 AND tax_rate_ppm <= 1000000));
    END IF;
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_locations_guest_cap' AND conrelid = 'geek_catering.locations'::regclass
    ) THEN
        ALTER TABLE geek_catering.locations
            ADD CONSTRAINT ck_locations_guest_cap
            CHECK (daily_guest_cap IS NULL OR daily_guest_cap > 0);
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS geek_catering.delivery_zones (
    id                       uuid PRIMARY KEY,
    location_id              uuid NOT NULL REFERENCES geek_catering.locations (id),
    name                     text NOT NULL,
    minimum_subtotal_cents   integer NOT NULL,
    fee_cents                integer NOT NULL,
    created_at               timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_delivery_zones_minimum CHECK (minimum_subtotal_cents >= 0),
    CONSTRAINT ck_delivery_zones_fee CHECK (fee_cents >= 0),
    CONSTRAINT uq_delivery_zones_name UNIQUE (location_id, name)
);
