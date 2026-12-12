-- 0152: each location's own time zone (blueprint Sprint 1.1).
--
-- An IANA name such as America/New_York. Every board and every time Geek-Cater shows uses it. NULL means not set yet: nothing
-- assumes a zone, and the location's boards ask for it in Settings › Location instead of showing times. A business created from
-- now on names its first location's zone when it is created.

ALTER TABLE geek_catering.locations ADD COLUMN IF NOT EXISTS time_zone text NULL;
ALTER TABLE geek_catering.locations DROP CONSTRAINT IF EXISTS ck_locations_time_zone;
ALTER TABLE geek_catering.locations ADD CONSTRAINT ck_locations_time_zone
    CHECK (time_zone IS NULL OR (length(time_zone) BETWEEN 1 AND 64 AND time_zone ~ '^[A-Za-z0-9_+\-]+(/[A-Za-z0-9_+\-]+)*$'));
