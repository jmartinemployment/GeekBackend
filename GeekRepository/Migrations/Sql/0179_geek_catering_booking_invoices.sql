-- 0179: the invoice lifecycle (blueprint Sprint 4.7).
--
-- One invoice per booking in Geek-Accounting. Catering records each Geek-Accounting document that belongs to a booking: the invoice,
-- a delta invoice for an increase after something was allocated, or a credit note for a decrease; what it covers (a credit counts
-- negative); its money by tax; and the part revisions it was made for. Their state comes from Geek-Accounting.

CREATE TABLE IF NOT EXISTS geek_catering.booking_invoices (
    business_id     uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id              uuid NOT NULL,
    booking_id      uuid NOT NULL,
    account_go_id   text NOT NULL,
    number          text NULL,
    kind            text NOT NULL,
    covered_cents   integer NOT NULL,
    groups          jsonb NOT NULL DEFAULT '[]'::jsonb,
    revisions       text NOT NULL DEFAULT '',
    created_at      timestamptz NOT NULL DEFAULT now(),
    voided_at       timestamptz NULL,
    CONSTRAINT pk_booking_invoices PRIMARY KEY (business_id, id),
    CONSTRAINT ck_booking_invoices_kind CHECK (kind IN ('invoice', 'delta', 'credit'))
);
CREATE INDEX IF NOT EXISTS ix_booking_invoices_booking ON geek_catering.booking_invoices (business_id, booking_id);

ALTER TABLE geek_catering.booking_invoices ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.booking_invoices FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.booking_invoices;
CREATE POLICY tenant_isolation ON geek_catering.booking_invoices
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.booking_invoices TO geek_catering_app;
