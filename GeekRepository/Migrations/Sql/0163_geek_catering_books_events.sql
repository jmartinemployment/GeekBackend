-- 0163: events from Geek-Accounting (blueprint Track P2.2).
--
-- Geek-Accounting tells catering about every change the moment it happens, as signed CloudEvents webhooks to GeekAPI. Each business
-- has one subscription for its granted workspace; GeekAPI keeps that subscription's signing secret sealed (AES-GCM, key only in
-- GeekAPI), so this database holds ciphertext only. Every event is recorded once by its id, so a replay changes nothing. The read copies
-- (customers, contacts, invoices) are Geek-Accounting's, never the truth: each row keeps the sequence of the event that last wrote it,
-- and an older event never overwrites a newer one.

ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS account_go_subscription_id text NULL;
ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS account_go_webhook_secret text NULL;
ALTER TABLE geek_catering.businesses DROP CONSTRAINT IF EXISTS ck_businesses_account_go_subscription;
ALTER TABLE geek_catering.businesses ADD CONSTRAINT ck_businesses_account_go_subscription CHECK (
    (account_go_subscription_id IS NULL AND account_go_webhook_secret IS NULL)
    OR (account_go_subscription_id IS NOT NULL AND account_go_webhook_secret IS NOT NULL AND account_go_company_id IS NOT NULL));

CREATE TABLE IF NOT EXISTS geek_catering.books_events (
    business_id   uuid NOT NULL REFERENCES geek_catering.businesses (id),
    event_id      text NOT NULL,
    sequence      bigint NOT NULL,
    type          text NOT NULL,
    received_at   timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_books_events PRIMARY KEY (business_id, event_id)
);

CREATE TABLE IF NOT EXISTS geek_catering.books_customers (
    business_id         uuid NOT NULL REFERENCES geek_catering.businesses (id),
    customer_id         text NOT NULL,
    name                text NOT NULL,
    email               text NULL,
    phone               text NULL,
    terms               text NULL,
    credit_limit_cents  bigint NULL,
    archived            boolean NOT NULL DEFAULT false,
    sequence            bigint NOT NULL,
    updated_at          timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_books_customers PRIMARY KEY (business_id, customer_id)
);

CREATE TABLE IF NOT EXISTS geek_catering.books_contacts (
    business_id   uuid NOT NULL REFERENCES geek_catering.businesses (id),
    contact_id    text NOT NULL,
    customer_id   text NOT NULL,
    name          text NOT NULL,
    email         text NULL,
    phone         text NULL,
    is_primary    boolean NOT NULL DEFAULT false,
    is_bill_to    boolean NOT NULL DEFAULT false,
    deleted       boolean NOT NULL DEFAULT false,
    sequence      bigint NOT NULL,
    updated_at    timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_books_contacts PRIMARY KEY (business_id, contact_id)
);
CREATE INDEX IF NOT EXISTS ix_books_contacts_customer ON geek_catering.books_contacts (business_id, customer_id);

CREATE TABLE IF NOT EXISTS geek_catering.books_invoices (
    business_id     uuid NOT NULL REFERENCES geek_catering.businesses (id),
    invoice_id      text NOT NULL,
    customer_id     text NULL,
    number          text NULL,
    status          text NOT NULL,
    total_cents     bigint NOT NULL,
    balance_cents   bigint NOT NULL,
    reference       text NULL,
    sequence        bigint NOT NULL,
    updated_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_books_invoices PRIMARY KEY (business_id, invoice_id)
);

DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY['books_events', 'books_customers', 'books_contacts', 'books_invoices']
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
