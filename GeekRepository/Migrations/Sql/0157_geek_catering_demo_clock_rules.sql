-- 0157: clock rules for the demo business (blueprint 1.4), so its storefront takes an order out of the box.
--
-- Only the demo business is touched, and only a rule it has not set: a 15-minute loading buffer, serve durations per service style,
-- and 30 minutes of travel for each of its zones.

UPDATE geek_catering.locations
SET loading_buffer_minutes = 15
WHERE business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11' AND loading_buffer_minutes IS NULL;

UPDATE geek_catering.locations
SET serve_minutes = '{"pickup": 30, "drop_off": 90, "buffet": 120, "plated": 150, "on_site": 180, "party_room": 180}'::jsonb || serve_minutes
WHERE business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11';

UPDATE geek_catering.delivery_zones
SET travel_minutes = 30
WHERE business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11' AND travel_minutes IS NULL;
