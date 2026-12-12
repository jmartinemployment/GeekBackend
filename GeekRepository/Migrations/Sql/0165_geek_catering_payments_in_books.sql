-- 0165: deposits as customer advances (blueprint Track P2.4).
--
-- A payment catering records for a connected business is also a receipt in its Geek-Accounting workspace, credited to the customer's
-- advances; it is applied to the job's invoice once that invoice is issued. The payment keeps the receipt's Geek-Accounting id (rcpt_...)
-- and how much of it is not applied to an invoice yet. Both stay NULL for a payment that has not reached Geek-Accounting.

ALTER TABLE geek_catering.payments ADD COLUMN IF NOT EXISTS account_go_receipt_id text NULL;
ALTER TABLE geek_catering.payments ADD COLUMN IF NOT EXISTS account_go_unapplied_cents integer NULL;
ALTER TABLE geek_catering.payments DROP CONSTRAINT IF EXISTS ck_payments_account_go_unapplied;
ALTER TABLE geek_catering.payments ADD CONSTRAINT ck_payments_account_go_unapplied CHECK (
    (account_go_receipt_id IS NULL AND account_go_unapplied_cents IS NULL)
    OR (account_go_receipt_id IS NOT NULL AND account_go_unapplied_cents BETWEEN 0 AND amount_cents));
CREATE UNIQUE INDEX IF NOT EXISTS ux_payments_account_go_receipt
    ON geek_catering.payments (business_id, account_go_receipt_id) WHERE account_go_receipt_id IS NOT NULL;
