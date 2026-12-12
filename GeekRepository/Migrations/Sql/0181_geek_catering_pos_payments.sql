-- Track P3.5 and P3.6: a payment taken through Geek-POS (its Geek-POS id, the method, and what was refunded since). It is Paid
-- (settling) until Geek-Accounting's receipt for it arrives (account_go_receipt_id), then Settled in books. No existing rows change.

ALTER TABLE geek_catering.payments
    ADD COLUMN IF NOT EXISTS pos_payment_id uuid NULL,
    ADD COLUMN IF NOT EXISTS method_summary text NULL,
    ADD COLUMN IF NOT EXISTS refunded_cents integer NOT NULL DEFAULT 0;

ALTER TABLE geek_catering.payments DROP CONSTRAINT IF EXISTS ck_payments_refunded;
ALTER TABLE geek_catering.payments ADD CONSTRAINT ck_payments_refunded CHECK (refunded_cents BETWEEN 0 AND amount_cents);
CREATE UNIQUE INDEX IF NOT EXISTS ux_payments_pos ON geek_catering.payments (business_id, pos_payment_id) WHERE pos_payment_id IS NOT NULL;
