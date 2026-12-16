-- 0194: DNN-style custom Portal Aliases, server-side opaque token index, and idempotent SaaS provisioning.
--
-- Platform wildcard subdomains (*.geek-cater.geekatyourspot.com) are retired. Custom Portal Aliases
-- (e.g. order.xyzcatering.com) stay in geek_catering.business_hosts with kind = 'custom' and explicit
-- DNS verification metadata. Emailed links (/p/[token], /order/confirmed/[token], /invite?code=...)
-- resolve their business server-side through token_business_index (PII-free hash -> business_id).

ALTER TABLE geek_catering.business_hosts
    ADD COLUMN IF NOT EXISTS verified_at timestamptz NULL,
    ADD COLUMN IF NOT EXISTS is_primary boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS verification_json jsonb NULL;

CREATE UNIQUE INDEX IF NOT EXISTS uq_business_hosts_primary
    ON geek_catering.business_hosts (business_id)
    WHERE is_primary = true;

GRANT UPDATE ON geek_catering.business_hosts TO geek_catering_app;

-- PII-free token-hash to business lookup so emailed links resolve server-side without tenant slugs in URLs.
CREATE TABLE IF NOT EXISTS geek_catering.token_business_index (
    token_hash  text PRIMARY KEY,
    kind        text NOT NULL,
    business_id uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    created_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_token_business_index_kind CHECK (kind IN ('proposal', 'order', 'invite'))
);

CREATE INDEX IF NOT EXISTS ix_token_business_index_business_id
    ON geek_catering.token_business_index (business_id);

GRANT SELECT, INSERT, DELETE ON geek_catering.token_business_index TO geek_catering_app;

-- Backfill existing proposal links (bytea -> standard base64) and client invitations (already base64 text) into token_business_index.
INSERT INTO geek_catering.token_business_index (token_hash, kind, business_id, created_at)
SELECT replace(encode(pl.token_hash, 'base64'), E'\n', ''), 'proposal', pl.business_id, pl.created_at
FROM geek_catering.proposal_links pl
ON CONFLICT (token_hash) DO NOTHING;

INSERT INTO geek_catering.token_business_index (token_hash, kind, business_id, created_at)
SELECT ci.token_hash, 'invite', ci.business_id, ci.created_at
FROM geek_catering.client_invites ci
ON CONFLICT (token_hash) DO NOTHING;

-- Idempotency table for scripted SaaS purchase provisioning (Geek-POS webhook / SuperUser).
CREATE TABLE IF NOT EXISTS geek_catering.saas_provision_requests (
    idempotency_key text PRIMARY KEY,
    business_id     uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    owner_email     text NULL,
    created_at      timestamptz NOT NULL DEFAULT now()
);

GRANT SELECT, INSERT ON geek_catering.saas_provision_requests TO geek_catering_app;
