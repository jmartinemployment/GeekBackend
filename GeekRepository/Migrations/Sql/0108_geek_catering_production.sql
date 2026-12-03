-- 0108: kitchen stations, one recipe per menu item, prep items, delivery proof, and the label kind.
--
-- A production move does not add a column and does not use xmin. The fulfillment xmin already
-- guards the status write. A proof is voided, never deleted. A label is another document kind
-- on the revision that already exists.

CREATE TABLE IF NOT EXISTS geek_catering.stations (
    id           uuid PRIMARY KEY,
    location_id  uuid NOT NULL REFERENCES geek_catering.locations (id),
    name         text NOT NULL,
    sort_order   integer NOT NULL,
    created_at   timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_stations_location_name UNIQUE (location_id, name),
    CONSTRAINT ck_stations_name CHECK (length(btrim(name)) > 0)
);

CREATE TABLE IF NOT EXISTS geek_catering.recipes (
    id                uuid PRIMARY KEY,
    location_id       uuid NOT NULL REFERENCES geek_catering.locations (id),
    catering_item_id  uuid NOT NULL UNIQUE REFERENCES geek_catering.catering_items (id),
    name              text NOT NULL,
    created_at        timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_recipes_name CHECK (length(btrim(name)) > 0)
);

CREATE TABLE IF NOT EXISTS geek_catering.prep_items (
    id                  uuid PRIMARY KEY,
    recipe_id           uuid NOT NULL REFERENCES geek_catering.recipes (id),
    station_id          uuid NOT NULL REFERENCES geek_catering.stations (id),
    name                text NOT NULL,
    quantity_per_unit   numeric(12, 3) NOT NULL,
    unit                text NOT NULL,
    sort_order          integer NOT NULL,
    CONSTRAINT ck_prep_items_name CHECK (length(btrim(name)) > 0),
    CONSTRAINT ck_prep_items_quantity CHECK (quantity_per_unit > 0),
    CONSTRAINT ck_prep_items_unit CHECK (length(btrim(unit)) > 0)
);

CREATE TABLE IF NOT EXISTS geek_catering.delivery_proofs (
    id              uuid PRIMARY KEY,
    fulfillment_id  uuid NOT NULL REFERENCES geek_catering.fulfillments (id),
    received_by     text NOT NULL,
    note            text NULL,
    delivered_at    timestamptz NOT NULL,
    voided_at       timestamptz NULL,
    void_reason     text NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_delivery_proofs_received CHECK (length(btrim(received_by)) > 0),
    CONSTRAINT ck_delivery_proofs_void CHECK (voided_at IS NULL OR length(btrim(void_reason)) > 0)
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_delivery_proofs_live
    ON geek_catering.delivery_proofs (fulfillment_id)
    WHERE voided_at IS NULL;

ALTER TABLE geek_catering.documents DROP CONSTRAINT IF EXISTS ck_documents_kind;
ALTER TABLE geek_catering.documents ADD CONSTRAINT ck_documents_kind
    CHECK (kind IN ('proposal', 'beo_kitchen', 'beo_foh', 'beo_driver', 'invoice', 'label'));
