-- 0107: House-account terms, a recorded deposit, and the PDF for one revision.
--
-- A payment is voided, never deleted. A document row is the PDF for one revision.
-- A later revision inserts new rows. The earlier PDF stays.
-- xmin is not a column.

ALTER TABLE geek_catering.accounts
    ADD COLUMN IF NOT EXISTS terms text NULL,
    ADD COLUMN IF NOT EXISTS credit_limit_cents integer NULL,
    ADD COLUMN IF NOT EXISTS tax_exempt boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS tax_certificate text NULL,
    ADD COLUMN IF NOT EXISTS tax_certificate_expires_on date NULL;

ALTER TABLE geek_catering.accounts DROP CONSTRAINT IF EXISTS ck_accounts_credit_limit;
ALTER TABLE geek_catering.accounts
    ADD CONSTRAINT ck_accounts_credit_limit CHECK (credit_limit_cents IS NULL OR credit_limit_cents >= 0);

CREATE TABLE IF NOT EXISTS geek_catering.payments (
    id              uuid PRIMARY KEY,
    booking_id      uuid NOT NULL REFERENCES geek_catering.bookings (id),
    fulfillment_id  uuid NULL REFERENCES geek_catering.fulfillments (id),
    amount_cents    integer NOT NULL,
    purpose         text NOT NULL,
    voided_at       timestamptz NULL,
    void_reason     text NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_payments_amount CHECK (amount_cents > 0),
    CONSTRAINT ck_payments_purpose CHECK (purpose IN ('deposit', 'balance'))
);

CREATE TABLE IF NOT EXISTS geek_catering.documents (
    id                    uuid PRIMARY KEY,
    fulfillment_id        uuid NULL REFERENCES geek_catering.fulfillments (id),
    proposal_version_id   uuid NULL REFERENCES geek_catering.proposal_versions (id),
    revision              integer NOT NULL,
    kind                  text NOT NULL,
    pdf                   bytea NOT NULL,
    voided_at             timestamptz NULL,
    created_at            timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_documents_owner CHECK (
        (fulfillment_id IS NOT NULL AND proposal_version_id IS NULL)
        OR (fulfillment_id IS NULL AND proposal_version_id IS NOT NULL)
    ),
    CONSTRAINT ck_documents_kind CHECK (kind IN ('proposal', 'beo_kitchen', 'beo_foh', 'beo_driver', 'invoice')),
    CONSTRAINT ck_documents_revision CHECK (revision >= 1)
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_documents_live_fulfillment
    ON geek_catering.documents (fulfillment_id, revision, kind)
    WHERE voided_at IS NULL AND fulfillment_id IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS uq_documents_live_proposal
    ON geek_catering.documents (proposal_version_id, kind)
    WHERE voided_at IS NULL AND proposal_version_id IS NOT NULL;
