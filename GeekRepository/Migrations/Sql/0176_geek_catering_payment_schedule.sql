-- 0176: deposit rules and the payment schedule (blueprint Sprint 4.3).
--
-- A location keeps its deposit rules (jsonb list of {channel, serviceStyle, depositPpm, balanceDaysBefore}). A booking keeps its
-- installments: catering's promise of what is due when. The money itself is Geek-Accounting's (receipts); payments are applied to
-- installments in due order when the schedule is read, and a fully paid installment never changes.

ALTER TABLE geek_catering.locations ADD COLUMN IF NOT EXISTS deposit_rules jsonb NOT NULL DEFAULT '[]'::jsonb;

CREATE TABLE IF NOT EXISTS geek_catering.booking_installments (
    business_id   uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id            uuid NOT NULL,
    booking_id    uuid NOT NULL,
    number        integer NOT NULL,
    kind          text NOT NULL,
    label         text NOT NULL,
    amount_cents  integer NOT NULL,
    due_at        timestamptz NOT NULL,
    created_at    timestamptz NOT NULL DEFAULT now(),
    updated_at    timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_booking_installments PRIMARY KEY (business_id, id),
    CONSTRAINT uq_booking_installments_number UNIQUE (business_id, booking_id, number),
    CONSTRAINT ck_booking_installments_kind CHECK (kind IN ('deposit', 'balance', 'additional')),
    CONSTRAINT ck_booking_installments_amount CHECK (amount_cents > 0)
);
CREATE INDEX IF NOT EXISTS ix_booking_installments_booking ON geek_catering.booking_installments (business_id, booking_id);

ALTER TABLE geek_catering.booking_installments ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.booking_installments FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.booking_installments;
CREATE POLICY tenant_isolation ON geek_catering.booking_installments
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.booking_installments TO geek_catering_app;
