-- 0160: the demo caterer is Brickell Table Catering (blueprint Sprint 1.7), a made-up caterer that uses Taipa's menu items.
--
-- Its kitchens are West Kitchen and Downtown Kitchen, and its zones are named for neighborhoods with no echo of a real restaurant
-- location. Only the demo business is touched. A location or zone is renamed only when no other one at the same place already has
-- the new name. Renamed zones get ZIP codes for their new neighborhood.

UPDATE geek_catering.businesses
SET name = 'Brickell Table Catering',
    brand = jsonb_set(COALESCE(brand, '{}'::jsonb), '{displayName}', '"Brickell Table Catering"')
WHERE id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11';

UPDATE geek_catering.locations
SET name = 'West Kitchen'
WHERE business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11' AND name ILIKE '%kendall%';

UPDATE geek_catering.locations
SET name = 'Downtown Kitchen'
WHERE business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11' AND (name ILIKE '%gables%' OR name ILIKE '%coral%');

-- Westchester replaces West Kendall, and Brickell replaces Coral Gables, each with its own ZIP codes.
DELETE FROM geek_catering.zone_postal_codes c
USING geek_catering.delivery_zones z
WHERE c.zone_id = z.id AND z.business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11' AND z.name IN ('West Kendall', 'Coral Gables');

UPDATE geek_catering.delivery_zones z
SET name = 'Westchester'
WHERE z.business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11' AND z.name = 'West Kendall'
  AND NOT EXISTS (SELECT 1 FROM geek_catering.delivery_zones o WHERE o.location_id = z.location_id AND o.name = 'Westchester');

UPDATE geek_catering.delivery_zones z
SET name = 'Brickell'
WHERE z.business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11' AND z.name = 'Coral Gables'
  AND NOT EXISTS (SELECT 1 FROM geek_catering.delivery_zones o WHERE o.location_id = z.location_id AND o.name = 'Brickell');

INSERT INTO geek_catering.zone_postal_codes (business_id, zone_id, location_id, postal_code)
SELECT z.business_id, z.id, z.location_id, codes.postal_code
FROM geek_catering.delivery_zones z
JOIN (VALUES
    ('Westchester', '33155'), ('Westchester', '33165'), ('Westchester', '33174'),
    ('Brickell', '33129'), ('Brickell', '33130'), ('Brickell', '33131')
) AS codes (zone_name, postal_code) ON codes.zone_name = z.name
WHERE z.business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11'
ON CONFLICT DO NOTHING;
