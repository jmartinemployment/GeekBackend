-- GeekSocial: a customer's business login and what it reaches.
--
-- Meta's Facebook Login for Business, with a system-user token, belongs to the customer's business portfolio and
-- not to one person. One login yields that business token (kept here encrypted, exactly as a Page token is kept on
-- social_accounts: GeekAPI holds the key, GeekRepository holds only ciphertext), the Pages and Instagram accounts
-- (social_accounts, as before), and the business's ad accounts, pixels and catalogs (business_assets).
--
-- A business belongs to one tenant: a second tenant presenting the same business is a conflict, never a takeover.
-- business_assets holds only what the platform listed at connection: an id, a name and how the business holds it.
-- Each connect replaces the whole set, so an asset the customer stopped sharing disappears. Idempotent.

CREATE TABLE IF NOT EXISTS geek_social.business_connections (
    id               uuid PRIMARY KEY,
    tenant_id        uuid NOT NULL REFERENCES geek_social.tenants (id),
    platform         text NOT NULL,
    business_id      text NOT NULL,
    status           text NOT NULL,
    token_cipher     bytea NOT NULL,
    token_iv         bytea NOT NULL,
    token_tag        bytea NOT NULL,
    token_expires_at timestamptz NULL,
    connected_at     timestamptz NOT NULL,
    version          integer NOT NULL DEFAULT 1,
    CONSTRAINT ck_business_connections_platform CHECK (platform IN ('facebook', 'instagram', 'linkedin_member', 'linkedin_organization')),
    CONSTRAINT ck_business_connections_status CHECK (status IN ('connected', 'reconnect_required')),
    CONSTRAINT ck_business_connections_business CHECK (length(btrim(business_id)) BETWEEN 1 AND 100)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_business_connections_platform_business ON geek_social.business_connections (platform, business_id);
CREATE INDEX IF NOT EXISTS ix_business_connections_tenant ON geek_social.business_connections (tenant_id);

CREATE TABLE IF NOT EXISTS geek_social.business_assets (
    id                     uuid PRIMARY KEY,
    tenant_id              uuid NOT NULL REFERENCES geek_social.tenants (id),
    business_connection_id uuid NOT NULL REFERENCES geek_social.business_connections (id) ON DELETE CASCADE,
    kind                   text NOT NULL,
    platform_asset_id      text NOT NULL,
    display_name           text NOT NULL,
    relation               text NOT NULL,
    listed_at              timestamptz NOT NULL,
    CONSTRAINT ck_business_assets_kind CHECK (kind IN ('ad_account', 'pixel', 'catalog')),
    CONSTRAINT ck_business_assets_relation CHECK (relation IN ('owned', 'client', 'accessible')),
    CONSTRAINT ck_business_assets_asset CHECK (length(btrim(platform_asset_id)) BETWEEN 1 AND 100)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_business_assets_connection_kind_asset ON geek_social.business_assets (business_connection_id, kind, platform_asset_id);
CREATE INDEX IF NOT EXISTS ix_business_assets_tenant ON geek_social.business_assets (tenant_id, kind);
