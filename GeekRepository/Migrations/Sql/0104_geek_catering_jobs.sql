-- 0104: OrderStack Catering jobs and quotes, still in geek_catering.
--
-- A quote is a lead plus proposal versions. It has no fulfillment until a draft is confirmed.
-- A phone order inserts a fulfillment immediately. Per-person quantity is computed in the
-- repository as ceil(guest_count / servings). Fixed quantity and the saved unit price stay.
-- xmin is the row version on bookings, proposal_versions, and fulfillments. It is not a column.

CREATE TABLE IF NOT EXISTS geek_catering.accounts (
    id              uuid PRIMARY KEY,
    location_id     uuid NOT NULL REFERENCES geek_catering.locations (id),
    name            text NOT NULL,
    billing_email   text NULL,
    created_at      timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS geek_catering.contacts (
    id          uuid PRIMARY KEY,
    name        text NOT NULL,
    email       text NULL,
    phone       text NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS geek_catering.account_contacts (
    account_id  uuid NOT NULL REFERENCES geek_catering.accounts (id),
    contact_id  uuid NOT NULL REFERENCES geek_catering.contacts (id),
    PRIMARY KEY (account_id, contact_id)
);

CREATE TABLE IF NOT EXISTS geek_catering.bookings (
    id          uuid PRIMARY KEY,
    location_id uuid NOT NULL REFERENCES geek_catering.locations (id),
    account_id  uuid NULL REFERENCES geek_catering.accounts (id),
    contact_id  uuid NULL REFERENCES geek_catering.contacts (id),
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS geek_catering.leads (
    id          uuid PRIMARY KEY,
    booking_id  uuid NOT NULL UNIQUE REFERENCES geek_catering.bookings (id),
    location_id uuid NOT NULL REFERENCES geek_catering.locations (id),
    source      text NULL,
    notes       text NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS geek_catering.proposal_versions (
    id                  uuid PRIMARY KEY,
    booking_id          uuid NOT NULL REFERENCES geek_catering.bookings (id),
    version_number      integer NOT NULL,
    guest_count         integer NOT NULL,
    service_style       text NOT NULL,
    kitchen_ready_at    timestamptz NOT NULL,
    driver_pickup_at    timestamptz NOT NULL,
    deliver_by_at       timestamptz NOT NULL,
    serve_end_at        timestamptz NOT NULL,
    venue               text NOT NULL,
    dietary_notes       text NULL,
    status              text NOT NULL,
    created_at          timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_proposal_versions_booking_number UNIQUE (booking_id, version_number),
    CONSTRAINT ck_proposal_versions_guest_count CHECK (guest_count >= 1),
    CONSTRAINT ck_proposal_versions_service_style CHECK (service_style IN ('pickup', 'drop_off', 'buffet', 'plated', 'on_site', 'party_room')),
    CONSTRAINT ck_proposal_versions_status CHECK (status IN ('draft', 'superseded', 'confirmed', 'cancelled'))
);

CREATE TABLE IF NOT EXISTS geek_catering.proposal_lines (
    id                      uuid PRIMARY KEY,
    proposal_version_id     uuid NOT NULL REFERENCES geek_catering.proposal_versions (id),
    catering_item_id        uuid NOT NULL REFERENCES geek_catering.catering_items (id),
    name                    text NOT NULL,
    pricing_mode            text NOT NULL,
    servings                integer NULL,
    quantity                integer NOT NULL,
    unit_price_cents        integer NOT NULL,
    sort_order              integer NOT NULL,
    CONSTRAINT ck_proposal_lines_pricing_mode CHECK (pricing_mode IN ('per_person', 'fixed')),
    CONSTRAINT ck_proposal_lines_quantity CHECK (quantity >= 1),
    CONSTRAINT ck_proposal_lines_price CHECK (unit_price_cents >= 0)
);

CREATE TABLE IF NOT EXISTS geek_catering.fulfillments (
    id                              uuid PRIMARY KEY,
    location_id                     uuid NOT NULL REFERENCES geek_catering.locations (id),
    booking_id                      uuid NULL REFERENCES geek_catering.bookings (id),
    account_id                      uuid NULL REFERENCES geek_catering.accounts (id),
    contact_id                      uuid NULL REFERENCES geek_catering.contacts (id),
    source_proposal_version_id      uuid NULL UNIQUE REFERENCES geek_catering.proposal_versions (id),
    channel                         text NOT NULL,
    service_style                   text NOT NULL,
    guest_count                     integer NOT NULL,
    venue                           text NOT NULL,
    dietary_notes                   text NULL,
    kitchen_ready_at                timestamptz NOT NULL,
    driver_pickup_at                timestamptz NOT NULL,
    deliver_by_at                   timestamptz NOT NULL,
    serve_end_at                    timestamptz NOT NULL,
    status                          text NOT NULL,
    revision                        integer NOT NULL,
    created_at                      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_fulfillments_guest_count CHECK (guest_count >= 1),
    CONSTRAINT ck_fulfillments_revision CHECK (revision >= 1),
    CONSTRAINT ck_fulfillments_channel CHECK (channel IN ('phone', 'storefront', 'proposal')),
    CONSTRAINT ck_fulfillments_service_style CHECK (service_style IN ('pickup', 'drop_off', 'buffet', 'plated', 'on_site', 'party_room')),
    CONSTRAINT ck_fulfillments_status CHECK (status IN ('draft', 'confirmed', 'in_production', 'out_for_delivery', 'cancelled'))
);

CREATE TABLE IF NOT EXISTS geek_catering.fulfillment_lines (
    id                  uuid PRIMARY KEY,
    fulfillment_id      uuid NOT NULL REFERENCES geek_catering.fulfillments (id),
    catering_item_id    uuid NOT NULL REFERENCES geek_catering.catering_items (id),
    name                text NOT NULL,
    pricing_mode        text NOT NULL,
    servings            integer NULL,
    quantity            integer NOT NULL,
    unit_price_cents    integer NOT NULL,
    sort_order          integer NOT NULL,
    CONSTRAINT ck_fulfillment_lines_pricing_mode CHECK (pricing_mode IN ('per_person', 'fixed')),
    CONSTRAINT ck_fulfillment_lines_quantity CHECK (quantity >= 1),
    CONSTRAINT ck_fulfillment_lines_price CHECK (unit_price_cents >= 0)
);

CREATE TABLE IF NOT EXISTS geek_catering.fulfillment_revisions (
    id              uuid PRIMARY KEY,
    fulfillment_id  uuid NOT NULL REFERENCES geek_catering.fulfillments (id),
    revision        integer NOT NULL,
    summary         text NOT NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_fulfillment_revisions UNIQUE (fulfillment_id, revision)
);
