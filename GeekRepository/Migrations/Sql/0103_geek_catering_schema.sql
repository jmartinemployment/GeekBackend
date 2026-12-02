-- 0103: OrderStack Catering, geek_catering, in GeekRepository's own database.
--
-- Raw SQL rather than an EF migration, the same as geek_crm and geek_social.
-- CateringDbContext maps every column by the snake_case of its property name.
-- The row version is Postgres xmin, not a column: EF maps CateringItemRow.Version with IsRowVersion.
--
-- One development location and two menu rows, so the staff menu has something to edit
-- before a second location exists. pricing_mode is per_person or fixed. A per_person
-- item requires servings (guests one unit feeds). A fixed item has no servings.

CREATE SCHEMA IF NOT EXISTS geek_catering;

CREATE TABLE IF NOT EXISTS geek_catering.locations (
    id          uuid PRIMARY KEY,
    name        text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS geek_catering.catering_items (
    id                  uuid PRIMARY KEY,
    location_id         uuid NOT NULL REFERENCES geek_catering.locations (id),
    name                text NOT NULL,
    pricing_mode        text NOT NULL,
    servings            integer NULL,
    lead_time_minutes   integer NOT NULL,
    min_qty             integer NULL,
    max_qty             integer NULL,
    unit_price_cents    integer NOT NULL,
    created_at          timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_catering_items_pricing_mode CHECK (pricing_mode IN ('per_person', 'fixed')),
    CONSTRAINT ck_catering_items_servings CHECK (
        (pricing_mode = 'per_person' AND servings IS NOT NULL AND servings > 0)
        OR (pricing_mode = 'fixed' AND servings IS NULL)
    ),
    CONSTRAINT ck_catering_items_lead_time CHECK (lead_time_minutes >= 0),
    CONSTRAINT ck_catering_items_price CHECK (unit_price_cents >= 0),
    CONSTRAINT ck_catering_items_qty CHECK (min_qty IS NULL OR max_qty IS NULL OR min_qty <= max_qty)
);

INSERT INTO geek_catering.locations (id, name)
VALUES ('a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11', 'Dev kitchen')
ON CONFLICT (id) DO NOTHING;

INSERT INTO geek_catering.catering_items
    (id, location_id, name, pricing_mode, servings, lead_time_minutes, min_qty, max_qty, unit_price_cents)
VALUES
    ('b0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11', 'a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11',
     'Box lunch', 'per_person', 1, 240, 1, NULL, 1800),
    ('b0eebc99-9c0b-4ef8-bb6d-6bb9bd380a12', 'a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11',
     'Sheet cake', 'fixed', NULL, 1440, 1, 4, 4500)
ON CONFLICT (id) DO NOTHING;
