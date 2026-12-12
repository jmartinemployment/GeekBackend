-- 0162: each business's own default Geek-Accounting tax (blueprint P2.1, until story 4.2 maps tax per category).
--
-- A taxed job's invoice lines carry this tax from the business's own workspace. It replaces GeekAPI's single GEEK_ACCOUNTING_TAX_ID,
-- which named one workspace's tax for every business. It can be set only while the business is connected, and is cleared with the
-- connection. A taxed job is refused, never sent with another workspace's tax, while it is unset.

ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS account_go_default_tax_id text NULL;
ALTER TABLE geek_catering.businesses DROP CONSTRAINT IF EXISTS ck_businesses_account_go_default_tax;
ALTER TABLE geek_catering.businesses ADD CONSTRAINT ck_businesses_account_go_default_tax
    CHECK (account_go_default_tax_id IS NULL OR (account_go_company_id IS NOT NULL AND length(btrim(account_go_default_tax_id)) > 0));
