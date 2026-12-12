-- 0151: Geek-Cater file records and per-business retention (blueprint Track P1.5).
--
-- Every upload GeekAPI signs is recorded here, so a business's retention can reach it. A business with no retention set
-- (file_retention_days NULL) keeps every file forever. When it sets a period, each delivery proof photo and signature gets its own
-- 'file.expire' step in scheduled_jobs (0150) at created_at + the period; nothing sweeps this table. Menu photos and logos are never
-- deleted by retention; staff remove them by replacing or deleting them.

ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS file_retention_days integer NULL;
ALTER TABLE geek_catering.businesses DROP CONSTRAINT IF EXISTS ck_businesses_file_retention_days;
ALTER TABLE geek_catering.businesses ADD CONSTRAINT ck_businesses_file_retention_days
    CHECK (file_retention_days IS NULL OR file_retention_days BETWEEN 1 AND 36500);

CREATE TABLE IF NOT EXISTS geek_catering.files (
    id           uuid PRIMARY KEY,
    business_id  uuid NOT NULL REFERENCES geek_catering.businesses (id),
    key          text NOT NULL,
    purpose      text NOT NULL,
    created_at   timestamptz NOT NULL DEFAULT now(),
    deleted_at   timestamptz NULL,
    CONSTRAINT uq_files_key UNIQUE (key),
    CONSTRAINT ck_files_purpose CHECK (purpose IN ('proof', 'signature', 'menu', 'logo')),
    CONSTRAINT ck_files_key_prefix CHECK (key LIKE replace(business_id::text, '-', '') || '/' || purpose || '/%')
);

CREATE INDEX IF NOT EXISTS ix_files_business_id ON geek_catering.files (business_id);

ALTER TABLE geek_catering.files ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.files FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.files;
CREATE POLICY tenant_isolation ON geek_catering.files
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE ON geek_catering.files TO geek_catering_app;

-- Clearing a business's retention removes its pending file.expire steps.
GRANT DELETE ON geek_catering.scheduled_jobs TO geek_catering_app;
