-- 0158: the short quote request (blueprint Sprint 1.5).
--
-- The lead keeps the guest's answers exactly as given: event date, approximate guests, service style ('not_sure' when the guest
-- did not know), budget and message. Its draft proposal leaves what the guest did not say empty (NULL): no stand-in clocks, style or
-- venue. Sending or confirming a version refuses one that is still missing any of them. Each location keeps its own quote reply time.

ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS event_date date NULL;
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS approximate_guests integer NULL;
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS service_style text NULL;
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS budget text NULL;
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS message text NULL;
ALTER TABLE geek_catering.leads DROP CONSTRAINT IF EXISTS ck_leads_approximate_guests;
ALTER TABLE geek_catering.leads ADD CONSTRAINT ck_leads_approximate_guests CHECK (approximate_guests IS NULL OR approximate_guests >= 1);
ALTER TABLE geek_catering.leads DROP CONSTRAINT IF EXISTS ck_leads_service_style;
ALTER TABLE geek_catering.leads ADD CONSTRAINT ck_leads_service_style
    CHECK (service_style IS NULL OR service_style IN ('pickup', 'drop_off', 'buffet', 'plated', 'on_site', 'party_room', 'not_sure'));

ALTER TABLE geek_catering.proposal_versions ALTER COLUMN guest_count DROP NOT NULL;
ALTER TABLE geek_catering.proposal_versions ALTER COLUMN service_style DROP NOT NULL;
ALTER TABLE geek_catering.proposal_versions ALTER COLUMN kitchen_ready_at DROP NOT NULL;
ALTER TABLE geek_catering.proposal_versions ALTER COLUMN driver_pickup_at DROP NOT NULL;
ALTER TABLE geek_catering.proposal_versions ALTER COLUMN deliver_by_at DROP NOT NULL;
ALTER TABLE geek_catering.proposal_versions ALTER COLUMN serve_end_at DROP NOT NULL;
ALTER TABLE geek_catering.proposal_versions ALTER COLUMN venue DROP NOT NULL;

ALTER TABLE geek_catering.locations ADD COLUMN IF NOT EXISTS quote_reply_time text NULL;
ALTER TABLE geek_catering.locations DROP CONSTRAINT IF EXISTS ck_locations_quote_reply_time;
ALTER TABLE geek_catering.locations ADD CONSTRAINT ck_locations_quote_reply_time
    CHECK (quote_reply_time IS NULL OR length(btrim(quote_reply_time)) BETWEEN 1 AND 60);

-- The demo business promises a reply within 2 business hours, so its quote page shows a reply time out of the box.
UPDATE geek_catering.locations SET quote_reply_time = '2 business hours'
WHERE business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11' AND quote_reply_time IS NULL;
