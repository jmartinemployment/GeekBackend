-- Track P3 (Geek-POS): the merchant a business takes payments as, whether its payment account is ready, the Geek-POS events
-- already applied, and disputes buyers opened. No existing rows change, so no per-business backfill is needed.

ALTER TABLE geek_catering.businesses
    ADD COLUMN IF NOT EXISTS pos_merchant_id uuid NULL,
    ADD COLUMN IF NOT EXISTS pos_status text NULL,
    ADD COLUMN IF NOT EXISTS pos_status_detail text NULL,
    ADD COLUMN IF NOT EXISTS pos_connected_at timestamptz NULL;

CREATE TABLE IF NOT EXISTS geek_catering.pos_event_receipts (
    business_id     uuid NOT NULL REFERENCES geek_catering.businesses (id),
    event_id        text NOT NULL,
    type            text NOT NULL,
    received_at     timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_pos_event_receipts PRIMARY KEY (business_id, event_id)
);
ALTER TABLE geek_catering.pos_event_receipts ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.pos_event_receipts FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.pos_event_receipts;
CREATE POLICY tenant_isolation ON geek_catering.pos_event_receipts
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.pos_event_receipts TO geek_catering_app;

CREATE TABLE IF NOT EXISTS geek_catering.pos_disputes (
    business_id     uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id              uuid NOT NULL,
    pos_dispute_id  uuid NOT NULL,
    fulfillment_id  uuid NULL,
    reference       text NULL,
    reason          text NULL,
    amount_cents    integer NOT NULL,
    currency        char(3) NOT NULL DEFAULT 'USD',
    status          text NOT NULL,
    outcome         text NULL,
    respond_by      timestamptz NULL,
    opened_at       timestamptz NOT NULL,
    closed_at       timestamptz NULL,
    CONSTRAINT pk_pos_disputes PRIMARY KEY (business_id, id),
    CONSTRAINT uq_pos_disputes_pos UNIQUE (business_id, pos_dispute_id),
    CONSTRAINT ck_pos_disputes_status CHECK (status IN ('open', 'closed'))
);
CREATE INDEX IF NOT EXISTS ix_pos_disputes_open ON geek_catering.pos_disputes (business_id) WHERE status = 'open';
ALTER TABLE geek_catering.pos_disputes ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.pos_disputes FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.pos_disputes;
CREATE POLICY tenant_isolation ON geek_catering.pos_disputes
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.pos_disputes TO geek_catering_app;
