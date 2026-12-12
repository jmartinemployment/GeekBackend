-- 0164: customers and contacts come from Geek-Accounting (blueprint Track P2.3).
--
-- A job or quote names its customer and contact by their Geek-Accounting public ids (cus_..., cont_...). Their names, emails,
-- phones and terms are read from the event-fed copy (books_customers, books_contacts; 0163). Catering keeps only what it alone
-- uses, per customer: the tax-exempt certificate and its expiry, PO and cost-center rules, pay-later, and default delivery notes.
--
-- A quote request is a lead, not a customer: it keeps what the guest typed (name, email, phone, company) on the lead until a
-- proposal is sent or the quote is confirmed. Then GeekAPI creates the customer in Geek-Accounting, the booking takes its ids,
-- and the lead's copy is cleared.
--
-- accounts, contacts and account_contacts, and the account_id/contact_id columns that point at them, are no longer written.
-- They hold earlier data only until its business connects Geek-Accounting: connecting creates each earlier account and contact
-- in the business's workspace, links its jobs, and deletes the old rows. A later migration drops the tables.

ALTER TABLE geek_catering.bookings ADD COLUMN IF NOT EXISTS account_go_customer_id text NULL;
ALTER TABLE geek_catering.bookings ADD COLUMN IF NOT EXISTS account_go_contact_id text NULL;
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS account_go_customer_id text NULL;
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS account_go_contact_id text NULL;
CREATE INDEX IF NOT EXISTS ix_bookings_account_go_customer ON geek_catering.bookings (business_id, account_go_customer_id);
CREATE INDEX IF NOT EXISTS ix_fulfillments_account_go_customer ON geek_catering.fulfillments (business_id, account_go_customer_id);

ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS requester_name text NULL;
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS requester_email text NULL;
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS requester_phone text NULL;
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS requester_company text NULL;

CREATE TABLE IF NOT EXISTS geek_catering.customer_settings (
    business_id                 uuid NOT NULL REFERENCES geek_catering.businesses (id),
    account_go_customer_id      text NOT NULL,
    tax_exempt                  boolean NOT NULL DEFAULT false,
    tax_certificate             text NULL,
    tax_certificate_expires_on  date NULL,
    po_required                 boolean NOT NULL DEFAULT false,
    cost_center_required        boolean NOT NULL DEFAULT false,
    pay_later                   boolean NOT NULL DEFAULT false,
    default_delivery_notes      text NULL,
    updated_at                  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_customer_settings PRIMARY KEY (business_id, account_go_customer_id),
    CONSTRAINT ck_customer_settings_certificate CHECK (NOT tax_exempt OR tax_certificate IS NOT NULL),
    CONSTRAINT ck_customer_settings_notes CHECK (default_delivery_notes IS NULL OR length(default_delivery_notes) <= 2000)
);

ALTER TABLE geek_catering.customer_settings ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.customer_settings FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.customer_settings;
CREATE POLICY tenant_isolation ON geek_catering.customer_settings
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.customer_settings TO geek_catering_app;

-- Every open quote keeps what its guest gave on the lead; its booking stops pointing at catering's own account and contact.
-- (Quotes already confirmed are jobs: they keep the old ids until their business connects Geek-Accounting.)
UPDATE geek_catering.leads l
SET requester_name = c.name,
    requester_email = c.email,
    requester_phone = c.phone,
    requester_company = a.name
FROM geek_catering.bookings b
LEFT JOIN geek_catering.contacts c ON c.id = b.contact_id
LEFT JOIN geek_catering.accounts a ON a.id = b.account_id
WHERE l.booking_id = b.id
  AND l.requester_name IS NULL
  AND NOT EXISTS (SELECT 1 FROM geek_catering.fulfillments f WHERE f.booking_id = b.id);

UPDATE geek_catering.bookings b
SET account_id = NULL, contact_id = NULL
WHERE EXISTS (SELECT 1 FROM geek_catering.leads l WHERE l.booking_id = b.id)
  AND NOT EXISTS (SELECT 1 FROM geek_catering.fulfillments f WHERE f.booking_id = b.id);

-- Account ids from the old shared Geek-Accounting workspace mean nothing in a business's own workspace.
UPDATE geek_catering.accounts SET account_go_customer_id = NULL WHERE account_go_customer_id IS NOT NULL;
