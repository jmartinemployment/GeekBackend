-- 0173: booking parts (blueprint Sprint 3.5).
--
-- A booking holds more than one fulfillment ("part"): a 7:30 breakfast drop and an 11:30 lunch drop for one client. Each part keeps its
-- own clocks, lines and revision, and may carry a name. The booking says whether the client sees a subtotal per part (on by default);
-- the proposal and invoice always show the booking total.

ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS part_name text NULL;
ALTER TABLE geek_catering.fulfillments DROP CONSTRAINT IF EXISTS ck_fulfillments_part_name;
ALTER TABLE geek_catering.fulfillments ADD CONSTRAINT ck_fulfillments_part_name CHECK (part_name IS NULL OR length(part_name) BETWEEN 1 AND 60);

ALTER TABLE geek_catering.bookings ADD COLUMN IF NOT EXISTS show_part_subtotals boolean NOT NULL DEFAULT true;

CREATE INDEX IF NOT EXISTS ix_fulfillments_booking ON geek_catering.fulfillments (booking_id);
