-- Content Studio Foundation: long-form source-library records. The crawler/extractor is deliberately
-- not implemented here; a manually entered URL is stored as pending until its real contract is wired.
CREATE TABLE IF NOT EXISTS geek_social.content_sources (
    id             uuid PRIMARY KEY,
    tenant_id      uuid NOT NULL REFERENCES geek_social.tenants (id),
    kind           text NOT NULL,
    canonical_url  text NOT NULL,
    status         text NOT NULL,
    title          text NULL,
    extracted_text text NULL,
    created_at     timestamptz NOT NULL,
    retrieved_at   timestamptz NULL,
    CONSTRAINT ck_content_sources_kind CHECK (kind IN ('url')),
    CONSTRAINT ck_content_sources_status CHECK (status IN ('pending_extraction', 'ready', 'failed')),
    CONSTRAINT ck_content_sources_url CHECK (length(btrim(canonical_url)) BETWEEN 1 AND 2048)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_content_sources_tenant_url
    ON geek_social.content_sources (tenant_id, canonical_url);
CREATE INDEX IF NOT EXISTS ix_content_sources_tenant_created
    ON geek_social.content_sources (tenant_id, created_at DESC);
