-- 0188: a proposal page that sells (blueprint Sprint 6).
--
-- Offers (6.6): every Send is an offer of one to three versions of a booking on one link. Accepting one closes the offer; a later
-- revision or a later Send supersedes it. A link made before offers existed (offer_id null) offers its one version.
--
-- Links (6.1, 6.5, 6.10): each link has its expiry, the first time a client opened it, and to whom and when it was emailed.
--
-- Versions (6.2, 6.3): a version the client accepted is "accepted" until its deposit is paid or staff confirm it into a job, then
-- "confirmed". The client's picks (optional lines, package choices, a gratuity above the house rate) are written as a new version marked
-- chosen_by_client, derived from the version offered. Choices stay open until choices_lock_at, set by staff.
--
-- Acceptance (6.3, settled 2026-12-13): a typed name and an explicit "I accept version N and its terms". The record keeps the typed
-- name, the UTC time, the IP address, the version offered and the version accepted, and the booking row version the client saw. Method
-- is 'typed_name'; signature is reserved for a drawn-signature pad a business may turn on later. The acceptance copy is a QuestPDF
-- document of kind 'acceptance'.
--
-- Change requests (6.4): what the client asked, with their name and email, until staff answer it with a new version or a new Send.
--
-- Notifications carry the quote they are about (viewed, change requested), and their type list is complete again: storefront_waiting
-- (Sprint 5.7) was missing from it.

-- Versions --------------------------------------------------------------------------------------------------------------------------
ALTER TABLE geek_catering.proposal_versions ADD COLUMN IF NOT EXISTS chosen_by_client boolean NOT NULL DEFAULT false;
ALTER TABLE geek_catering.proposal_versions ADD COLUMN IF NOT EXISTS derived_from_version_id uuid NULL REFERENCES geek_catering.proposal_versions (id);
ALTER TABLE geek_catering.proposal_versions ADD COLUMN IF NOT EXISTS choices_lock_at timestamptz NULL;
ALTER TABLE geek_catering.proposal_versions DROP CONSTRAINT IF EXISTS ck_proposal_versions_status;
ALTER TABLE geek_catering.proposal_versions ADD CONSTRAINT ck_proposal_versions_status
    CHECK (status IN ('draft', 'superseded', 'accepted', 'confirmed', 'cancelled'));

-- Offers ----------------------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS geek_catering.proposal_offers (
    business_id          uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id                   uuid NOT NULL,
    booking_id           uuid NOT NULL,
    version_ids          jsonb NOT NULL,
    accepted_version_id  uuid NULL,
    closed_at            timestamptz NULL,
    superseded_at        timestamptz NULL,
    created_at           timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_proposal_offers PRIMARY KEY (business_id, id),
    CONSTRAINT uq_proposal_offers_id UNIQUE (id),
    CONSTRAINT ck_proposal_offers_versions CHECK (jsonb_typeof(version_ids) = 'array' AND jsonb_array_length(version_ids) BETWEEN 1 AND 3)
);
CREATE INDEX IF NOT EXISTS ix_proposal_offers_booking ON geek_catering.proposal_offers (business_id, booking_id, created_at DESC);

-- Links -----------------------------------------------------------------------------------------------------------------------------
ALTER TABLE geek_catering.proposal_links ADD COLUMN IF NOT EXISTS offer_id uuid NULL REFERENCES geek_catering.proposal_offers (id);
ALTER TABLE geek_catering.proposal_links ADD COLUMN IF NOT EXISTS expires_at timestamptz NULL;
ALTER TABLE geek_catering.proposal_links ADD COLUMN IF NOT EXISTS first_viewed_at timestamptz NULL;
ALTER TABLE geek_catering.proposal_links ADD COLUMN IF NOT EXISTS emailed_to text NULL;
ALTER TABLE geek_catering.proposal_links ADD COLUMN IF NOT EXISTS emailed_at timestamptz NULL;

-- Acceptances -----------------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS geek_catering.proposal_acceptances (
    business_id           uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id                    uuid NOT NULL,
    booking_id            uuid NOT NULL,
    link_id               uuid NOT NULL,
    offer_id              uuid NULL,
    offered_version_id    uuid NOT NULL,
    accepted_version_id   uuid NOT NULL,
    version_number        integer NOT NULL,
    method                text NOT NULL DEFAULT 'typed_name',
    signer_name           text NOT NULL,
    signature             jsonb NULL,
    ip_address            text NULL,
    user_agent            text NULL,
    booking_row_version   bigint NOT NULL,
    fulfillment_id        uuid NULL,
    deposit_cents         integer NOT NULL DEFAULT 0,
    payment_failed_at     timestamptz NULL,
    accepted_at           timestamptz NOT NULL,
    CONSTRAINT pk_proposal_acceptances PRIMARY KEY (business_id, id),
    CONSTRAINT uq_proposal_acceptances_booking UNIQUE (booking_id),
    CONSTRAINT ck_proposal_acceptances_method CHECK (method IN ('typed_name', 'drawn_signature')),
    CONSTRAINT ck_proposal_acceptances_name CHECK (length(btrim(signer_name)) BETWEEN 2 AND 120),
    CONSTRAINT ck_proposal_acceptances_deposit CHECK (deposit_cents >= 0)
);

-- Change requests -------------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS geek_catering.proposal_change_requests (
    business_id           uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id                    uuid NOT NULL,
    booking_id            uuid NOT NULL,
    lead_id               uuid NOT NULL,
    link_id               uuid NOT NULL,
    proposal_version_id   uuid NOT NULL,
    name                  text NOT NULL,
    email                 text NOT NULL,
    body                  text NOT NULL,
    created_at            timestamptz NOT NULL DEFAULT now(),
    resolved_at           timestamptz NULL,
    CONSTRAINT pk_proposal_change_requests PRIMARY KEY (business_id, id),
    CONSTRAINT ck_proposal_change_requests_name CHECK (length(btrim(name)) BETWEEN 1 AND 120),
    CONSTRAINT ck_proposal_change_requests_body CHECK (length(btrim(body)) BETWEEN 1 AND 2000)
);
CREATE INDEX IF NOT EXISTS ix_proposal_change_requests_open ON geek_catering.proposal_change_requests (business_id, booking_id)
    WHERE resolved_at IS NULL;

DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY['proposal_offers', 'proposal_acceptances', 'proposal_change_requests']
    LOOP
        EXECUTE format('ALTER TABLE geek_catering.%I ENABLE ROW LEVEL SECURITY', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I FORCE ROW LEVEL SECURITY', tbl);
        EXECUTE format('DROP POLICY IF EXISTS tenant_isolation ON geek_catering.%I', tbl);
        EXECUTE format(
            'CREATE POLICY tenant_isolation ON geek_catering.%I '
            'USING (business_id = nullif(current_setting(''app.business_id'', true), '''')::uuid) '
            'WITH CHECK (business_id = nullif(current_setting(''app.business_id'', true), '''')::uuid)',
            tbl);
        EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.%I TO geek_catering_app', tbl);
    END LOOP;
END
$$;

-- Documents: the acceptance copy --------------------------------------------------------------------------------------------------
ALTER TABLE geek_catering.documents DROP CONSTRAINT IF EXISTS ck_documents_kind;
ALTER TABLE geek_catering.documents ADD CONSTRAINT ck_documents_kind
    CHECK (kind IN ('proposal', 'acceptance', 'beo_kitchen', 'beo_foh', 'beo_driver', 'invoice', 'label'));

-- Notifications ---------------------------------------------------------------------------------------------------------------------
ALTER TABLE geek_catering.notifications ADD COLUMN IF NOT EXISTS quote_id uuid NULL;
ALTER TABLE geek_catering.notifications DROP CONSTRAINT IF EXISTS ck_notifications_type;
ALTER TABLE geek_catering.notifications ADD CONSTRAINT ck_notifications_type
    CHECK (type IN ('payment_recorded', 'storefront_order', 'storefront_waiting', 'proposal_viewed', 'proposal_change_requested',
        'proposal_accepted', 'proposal_deposit_paid'));
