-- 0154: the rules that derive a job's clocks from its deliver-by time (blueprint Sprint 1.2).
--
-- Driver pickup is deliver-by minus the delivery zone's travel minutes; kitchen ready is driver pickup minus the location's
-- loading buffer; serve end is deliver-by plus the service style's default serve duration. NULL means the business has not set
-- that rule, and the clock it would derive is typed by hand instead: nothing assumes a number.

ALTER TABLE geek_catering.locations ADD COLUMN IF NOT EXISTS loading_buffer_minutes integer NULL;
ALTER TABLE geek_catering.locations ADD COLUMN IF NOT EXISTS serve_minutes jsonb NOT NULL DEFAULT '{}'::jsonb;
ALTER TABLE geek_catering.locations DROP CONSTRAINT IF EXISTS ck_locations_loading_buffer_minutes;
ALTER TABLE geek_catering.locations ADD CONSTRAINT ck_locations_loading_buffer_minutes
    CHECK (loading_buffer_minutes IS NULL OR loading_buffer_minutes BETWEEN 0 AND 1440);
ALTER TABLE geek_catering.locations DROP CONSTRAINT IF EXISTS ck_locations_serve_minutes;
ALTER TABLE geek_catering.locations ADD CONSTRAINT ck_locations_serve_minutes CHECK (jsonb_typeof(serve_minutes) = 'object');

ALTER TABLE geek_catering.delivery_zones ADD COLUMN IF NOT EXISTS travel_minutes integer NULL;
ALTER TABLE geek_catering.delivery_zones DROP CONSTRAINT IF EXISTS ck_delivery_zones_travel_minutes;
ALTER TABLE geek_catering.delivery_zones ADD CONSTRAINT ck_delivery_zones_travel_minutes
    CHECK (travel_minutes IS NULL OR travel_minutes BETWEEN 0 AND 1440);
