-- 0185: the storefront's checkout and waiting orders (blueprint Sprint 5.6 and 5.7).
--
-- A storefront order paid by card is placed as a draft job held for payment until hold_expires_at; a 'storefront.hold' step in
-- scheduled_jobs releases it at that moment when it is still unpaid (nothing sweeps). An order over the location's auto-accept limit
-- waits as a draft with awaiting_acceptance until staff accept or decline it. guest_token is the guest's own link to the order. The
-- booking keeps the PO, cost center and tax-exempt request the guest gave at checkout.
--
-- house_account_codes holds the sign-in codes emailed to a house account (a pay-later customer) so the guest may pay on invoice:
-- only a hash of each code, its expiry, and its tries.

ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS hold_expires_at timestamptz NULL;
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS awaiting_acceptance boolean NOT NULL DEFAULT false;
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS guest_token text NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_fulfillments_guest_token ON geek_catering.fulfillments (guest_token) WHERE guest_token IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_fulfillments_awaiting_acceptance ON geek_catering.fulfillments (business_id) WHERE awaiting_acceptance;

ALTER TABLE geek_catering.bookings ADD COLUMN IF NOT EXISTS po_number text NULL;
ALTER TABLE geek_catering.bookings ADD COLUMN IF NOT EXISTS cost_center text NULL;
ALTER TABLE geek_catering.bookings ADD COLUMN IF NOT EXISTS tax_exempt_requested boolean NOT NULL DEFAULT false;

CREATE TABLE IF NOT EXISTS geek_catering.house_account_codes (
    business_id  uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id           uuid NOT NULL,
    email        text NOT NULL,
    customer_id  text NOT NULL,
    contact_id   text NULL,
    code_hash    text NOT NULL,
    expires_at   timestamptz NOT NULL,
    attempts     integer NOT NULL DEFAULT 0,
    used_at      timestamptz NULL,
    created_at   timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_house_account_codes PRIMARY KEY (business_id, id),
    CONSTRAINT ck_house_account_codes_attempts CHECK (attempts >= 0)
);
CREATE INDEX IF NOT EXISTS ix_house_account_codes_email ON geek_catering.house_account_codes (business_id, email, created_at DESC);

ALTER TABLE geek_catering.house_account_codes ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.house_account_codes FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.house_account_codes;
CREATE POLICY tenant_isolation ON geek_catering.house_account_codes
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE ON geek_catering.house_account_codes TO geek_catering_app;
