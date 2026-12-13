-- 0183: Settings › Ordering (blueprint Sprint 5.1).
--
-- A location keeps its storefront ordering settings as one jsonb object (CateringOrderingSettings): slot length and hours, delivery
-- hours, notice, capacity per slot in orders or dollars, cut-offs, the auto-accept limit, the service styles guests can choose online,
-- and blocked days with their reasons. '{}' is the stated defaults, so a location that never saved the page still has slots.

ALTER TABLE geek_catering.locations ADD COLUMN IF NOT EXISTS ordering jsonb NOT NULL DEFAULT '{}'::jsonb;

-- The demo caterer shows the storefront's limits out of the box: three orders per slot, deliveries from 10:30 am to 2:00 pm, and
-- Christmas Day blocked. Only the demo business is touched, and only while it has saved no ordering settings of its own. Run inside
-- that business (app.business_id), so forced row-level security never hides its rows.
DO $$
DECLARE
    b record;
BEGIN
    FOR b IN SELECT id FROM geek_catering.businesses WHERE id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11'
    LOOP
        PERFORM set_config('app.business_id', b.id::text, true);
        UPDATE geek_catering.locations
           SET ordering = jsonb_build_object(
                   'slotMinutes', 30, 'opensAt', '10:00:00', 'closesAt', '19:00:00',
                   'deliveryFrom', '10:30:00', 'deliveryUntil', '14:00:00', 'leadHours', 24,
                   'capacityKind', 'orders', 'capacityPerSlot', 3, 'autoAcceptLimitCents', 150000,
                   'onlineStyles', jsonb_build_array('pickup', 'drop_off'),
                   'blockedDays', jsonb_build_array(jsonb_build_object('date', '2026-12-25', 'reason', 'Christmas Day')))
         WHERE business_id = b.id AND ordering = '{}'::jsonb;
    END LOOP;
    PERFORM set_config('app.business_id', '', true);
END
$$;
