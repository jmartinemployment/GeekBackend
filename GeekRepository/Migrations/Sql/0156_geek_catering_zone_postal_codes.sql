-- 0156: the postal codes each delivery zone serves (blueprint Sprint 1.4).
--
-- A guest's address finds its zone by postal code. Codes are stored normalized (trimmed, upper case, single spaces, a US ZIP+4
-- reduced to its five digits). One code belongs to at most one zone at a location, so an address never matches two zones.

CREATE TABLE IF NOT EXISTS geek_catering.zone_postal_codes (
    business_id     uuid NOT NULL REFERENCES geek_catering.businesses (id),
    zone_id         uuid NOT NULL REFERENCES geek_catering.delivery_zones (id) ON DELETE CASCADE,
    location_id     uuid NOT NULL REFERENCES geek_catering.locations (id),
    postal_code     text NOT NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_zone_postal_codes PRIMARY KEY (zone_id, postal_code),
    CONSTRAINT uq_zone_postal_codes_location UNIQUE (location_id, postal_code),
    CONSTRAINT ck_zone_postal_codes_code CHECK (postal_code = upper(btrim(postal_code)) AND length(postal_code) BETWEEN 2 AND 12)
);

CREATE INDEX IF NOT EXISTS ix_zone_postal_codes_business_id ON geek_catering.zone_postal_codes (business_id);

ALTER TABLE geek_catering.zone_postal_codes ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.zone_postal_codes FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.zone_postal_codes;
CREATE POLICY tenant_isolation ON geek_catering.zone_postal_codes
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.zone_postal_codes TO geek_catering_app;

-- The demo business's Miami zones get sample ZIPs so a guest order works out of the box. Only zones with these names in the demo
-- business are touched, and a code another zone at the location already serves is skipped.
INSERT INTO geek_catering.zone_postal_codes (business_id, zone_id, location_id, postal_code)
SELECT z.business_id, z.id, z.location_id, codes.postal_code
FROM geek_catering.delivery_zones z
JOIN (VALUES
    ('West Kendall', '33183'), ('West Kendall', '33186'), ('West Kendall', '33193'),
    ('The Hammocks', '33196'),
    ('Coral Gables', '33134'), ('Coral Gables', '33146'),
    ('Coconut Grove', '33133'),
    ('Brickell', '33129'), ('Brickell', '33130'), ('Brickell', '33131')
) AS codes (zone_name, postal_code) ON codes.zone_name = z.name
WHERE z.business_id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11'
ON CONFLICT DO NOTHING;
