-- 0167: one person, several customers (blueprint Sprint 2.2).
--
-- A Geek-Accounting contact can belong to several customers, with a role at each, and Geek-Accounting sends contact.changed once per
-- customer. The event-fed copy keeps one row per contact and customer, so the same person shows on both customers, and removing them
-- from one customer leaves the other.

ALTER TABLE geek_catering.books_contacts ADD COLUMN IF NOT EXISTS role text NULL;
ALTER TABLE geek_catering.books_contacts DROP CONSTRAINT IF EXISTS pk_books_contacts;
ALTER TABLE geek_catering.books_contacts ADD CONSTRAINT pk_books_contacts PRIMARY KEY (business_id, contact_id, customer_id);
CREATE INDEX IF NOT EXISTS ix_books_contacts_contact ON geek_catering.books_contacts (business_id, contact_id);
