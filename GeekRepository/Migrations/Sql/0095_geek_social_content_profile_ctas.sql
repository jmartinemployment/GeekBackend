-- Content Studio Foundation: grounding profile and reusable CTAs. Each is tenant-scoped.
CREATE TABLE IF NOT EXISTS geek_social.content_profiles (
    tenant_id uuid PRIMARY KEY REFERENCES geek_social.tenants (id),
    target_audiences text NOT NULL DEFAULT '', desired_outcomes text NOT NULL DEFAULT '',
    recurring_obstacles text NOT NULL DEFAULT '', offers text NOT NULL DEFAULT '',
    evidence text NOT NULL DEFAULT '', preferred_voice text NOT NULL DEFAULT '', updated_at timestamptz NOT NULL
);
CREATE TABLE IF NOT EXISTS geek_social.content_ctas (
    id uuid PRIMARY KEY, tenant_id uuid NOT NULL REFERENCES geek_social.tenants (id),
    label text NOT NULL, purpose text NOT NULL, target_url text NOT NULL, is_active boolean NOT NULL DEFAULT true,
    CONSTRAINT ck_content_ctas_label CHECK (length(btrim(label)) BETWEEN 1 AND 120),
    CONSTRAINT ck_content_ctas_target_url CHECK (length(btrim(target_url)) BETWEEN 1 AND 2048)
);
CREATE INDEX IF NOT EXISTS ix_content_ctas_tenant ON geek_social.content_ctas (tenant_id, is_active);
