-- 0120: where a catering account and a job's invoice live in Geek Accounting (AccountGo).
--
-- AccountGo keeps the customer and the invoice. Catering keeps the job, plus the AccountGo id of the customer an
-- account bills to and of each invoice sent for a job revision. The ids are AccountGo public ids (cus_..., inv_...).
-- They are text, not foreign keys: AccountGo is another application with its own database, reached over its HTTP API.
-- An invoice is sent once per job revision. A later revision may send another. The earlier row stays.

ALTER TABLE geek_catering.accounts
    ADD COLUMN IF NOT EXISTS account_go_customer_id text NULL;

CREATE UNIQUE INDEX IF NOT EXISTS ux_accounts_account_go_customer
    ON geek_catering.accounts (location_id, account_go_customer_id)
    WHERE account_go_customer_id IS NOT NULL;

CREATE TABLE IF NOT EXISTS geek_catering.account_go_documents (
    id                uuid PRIMARY KEY,
    fulfillment_id    uuid NOT NULL REFERENCES geek_catering.fulfillments (id),
    revision          integer NOT NULL,
    kind              text NOT NULL,
    account_go_id     text NOT NULL,
    account_go_number text NULL,
    created_at        timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_account_go_documents_revision CHECK (revision > 0),
    CONSTRAINT ck_account_go_documents_kind CHECK (kind IN ('invoice')),
    CONSTRAINT ux_account_go_documents_revision UNIQUE (fulfillment_id, kind, revision)
);

CREATE INDEX IF NOT EXISTS ix_account_go_documents_fulfillment
    ON geek_catering.account_go_documents (fulfillment_id);
