-- 0190: calendar, rooms, and papers (blueprint Sprint 8).
--
-- Rooms (8.4): a location's party rooms, each with how many guests it seats. A party-room job holds one room; a save that puts two
-- jobs in the same room at the same time, or more guests than the room seats, warns and needs a reason to continue.
--
-- Pack list (8.5): what each service style always takes (the business's pack defaults, for example chafers and sterno for a buffet),
-- and what each item needs, scaled by how many are ordered (the item's equipment).
--
-- Papers (8.5, 8.6): the pack list, the buffet cards and the dish labels join the papers kept for each revision.
--
-- Blocked days (8.3) stay in the location's ordering settings; "Also close online ordering" is a field of each blocked day there.

-- Rooms ------------------------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS geek_catering.rooms (
    business_id    uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id             uuid NOT NULL,
    location_id    uuid NOT NULL REFERENCES geek_catering.locations (id),
    name           text NOT NULL,
    capacity       integer NOT NULL,
    active         boolean NOT NULL DEFAULT true,
    created_at     timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_rooms PRIMARY KEY (business_id, id),
    CONSTRAINT uq_rooms_id UNIQUE (id),
    CONSTRAINT ck_rooms_name CHECK (length(btrim(name)) BETWEEN 1 AND 60),
    CONSTRAINT ck_rooms_capacity CHECK (capacity BETWEEN 1 AND 10000)
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_rooms_location_name ON geek_catering.rooms (business_id, location_id, lower(btrim(name)));

ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS room_id uuid NULL REFERENCES geek_catering.rooms (id);
CREATE INDEX IF NOT EXISTS ix_fulfillments_room ON geek_catering.fulfillments (business_id, room_id, deliver_by_at) WHERE room_id IS NOT NULL;

-- Pack list --------------------------------------------------------------------------------------------------------------------------
ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS pack_defaults jsonb NOT NULL DEFAULT '{
  "buffet": [
    {"name": "Chafing dish", "quantity": 1, "perGuests": 25},
    {"name": "Sterno", "quantity": 2, "perGuests": 25},
    {"name": "Serving utensils", "quantity": 2, "perGuests": 25},
    {"name": "Plates", "quantity": 1, "perGuests": 1},
    {"name": "Napkins", "quantity": 2, "perGuests": 1},
    {"name": "Cutlery set", "quantity": 1, "perGuests": 1}
  ],
  "drop_off": [
    {"name": "Serving utensils", "quantity": 1, "perGuests": 20},
    {"name": "Plates", "quantity": 1, "perGuests": 1},
    {"name": "Napkins", "quantity": 2, "perGuests": 1},
    {"name": "Cutlery set", "quantity": 1, "perGuests": 1}
  ],
  "on_site": [
    {"name": "Chafing dish", "quantity": 1, "perGuests": 25},
    {"name": "Sterno", "quantity": 2, "perGuests": 25},
    {"name": "Serving utensils", "quantity": 2, "perGuests": 25},
    {"name": "Table linen", "quantity": 1, "perGuests": 50}
  ],
  "plated": [
    {"name": "Plates", "quantity": 2, "perGuests": 1},
    {"name": "Cutlery set", "quantity": 1, "perGuests": 1},
    {"name": "Napkins", "quantity": 1, "perGuests": 1}
  ]
}'::jsonb;

ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS equipment jsonb NOT NULL DEFAULT '[]'::jsonb;

-- Papers -----------------------------------------------------------------------------------------------------------------------------
ALTER TABLE geek_catering.documents DROP CONSTRAINT IF EXISTS ck_documents_kind;
ALTER TABLE geek_catering.documents ADD CONSTRAINT ck_documents_kind
    CHECK (kind IN ('proposal', 'acceptance', 'beo_kitchen', 'beo_foh', 'beo_driver', 'invoice', 'label', 'pack_list', 'buffet_cards',
                    'dish_labels'));

DO $$
BEGIN
    ALTER TABLE geek_catering.rooms ENABLE ROW LEVEL SECURITY;
    ALTER TABLE geek_catering.rooms FORCE ROW LEVEL SECURITY;
    DROP POLICY IF EXISTS tenant_isolation ON geek_catering.rooms;
    CREATE POLICY tenant_isolation ON geek_catering.rooms
        USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
        WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
    GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.rooms TO geek_catering_app;
END
$$;
