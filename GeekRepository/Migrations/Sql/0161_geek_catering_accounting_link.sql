-- 0161: each business's own Geek-Accounting workspace (blueprint Track P2.1).
--
-- A business admin connects it through a consent handshake in Geek-Accounting: the same GeekOAuth person must approve, as Owner or
-- Admin of the workspace. Geek-Accounting keeps the grant and refuses any other workspace; catering keeps which workspace it was
-- granted, who connected it and when. No shared integration key and no process-wide session remain.

ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS account_go_company_id text NULL;
ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS account_go_org_slug text NULL;
ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS account_go_org_name text NULL;
ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS account_go_connected_at timestamptz NULL;
ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS account_go_connected_by text NULL;
-- A link is all of these or none of them.
ALTER TABLE geek_catering.businesses DROP CONSTRAINT IF EXISTS ck_businesses_account_go_link;
ALTER TABLE geek_catering.businesses ADD CONSTRAINT ck_businesses_account_go_link CHECK (
    (account_go_company_id IS NULL AND account_go_org_slug IS NULL AND account_go_org_name IS NULL
        AND account_go_connected_at IS NULL AND account_go_connected_by IS NULL)
    OR (account_go_company_id IS NOT NULL AND account_go_org_slug IS NOT NULL AND account_go_org_name IS NOT NULL
        AND account_go_connected_at IS NOT NULL AND account_go_connected_by IS NOT NULL));
