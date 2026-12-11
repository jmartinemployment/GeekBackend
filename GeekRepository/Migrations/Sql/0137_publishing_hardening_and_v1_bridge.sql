-- 0137: Publishing hardening and v1 bridge.
--
--   * geek_publishing.data_protection_keys: persistent ASP.NET Core Data Protection key ring written by GeekAPI
--     through GeekRepository so OAuth state survives Railway deploys and restarts.
--   * geek_publishing.social_accounts: adds token_key_version (which key id in PUBLISHING_ENCRYPTION_KEY sealed the
--     stored token, backfilled from the ciphertext prefix) and platform_user_id (the authorizing Meta user id so
--     Meta Data Deletion and Deauthorize callbacks can find and remove geek_publishing accounts as well as
--     geek_social accounts).
--   * geek_publishing.step_failures: persistent operator-visible step failures for Publishing (deletion callbacks,
--     retention purge, and account/connector failures), purged on a 30-day rolling window.
--
-- Additive only and idempotent: every object is created IF NOT EXISTS and every backfill is guarded.

CREATE TABLE IF NOT EXISTS geek_publishing.data_protection_keys (
    id            uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    friendly_name varchar(255) NOT NULL,
    xml           text         NOT NULL,
    created_at    timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ck_data_protection_keys_friendly_name CHECK (length(btrim(friendly_name)) BETWEEN 1 AND 255),
    CONSTRAINT ck_data_protection_keys_xml CHECK (length(btrim(xml)) > 0)
);

CREATE INDEX IF NOT EXISTS ix_data_protection_keys_created_at
    ON geek_publishing.data_protection_keys (created_at ASC);

ALTER TABLE geek_publishing.social_accounts ADD COLUMN IF NOT EXISTS token_key_version varchar(32) NULL;
ALTER TABLE geek_publishing.social_accounts ADD COLUMN IF NOT EXISTS platform_user_id varchar(255) NULL;

UPDATE geek_publishing.social_accounts
   SET token_key_version = split_part(access_token, '.', 1)
 WHERE NOT demo
   AND access_token IS NOT NULL
   AND position('.' IN access_token) > 1
   AND length(split_part(access_token, '.', 1)) BETWEEN 1 AND 32
   AND token_key_version IS NULL;

CREATE INDEX IF NOT EXISTS ix_social_accounts_platform_user
    ON geek_publishing.social_accounts (platform, platform_user_id)
    WHERE platform_user_id IS NOT NULL;

CREATE TABLE IF NOT EXISTS geek_publishing.step_failures (
    id           uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id uuid         NULL REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    step         varchar(100) NOT NULL,
    code         varchar(64)  NOT NULL,
    occurred_at  timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ck_publishing_step_failures_step CHECK (length(btrim(step)) BETWEEN 1 AND 100),
    CONSTRAINT ck_publishing_step_failures_code CHECK (code ~ '^[a-z_]{1,64}$')
);

CREATE INDEX IF NOT EXISTS ix_publishing_step_failures_workspace_occurred
    ON geek_publishing.step_failures (workspace_id, occurred_at DESC);

CREATE INDEX IF NOT EXISTS ix_publishing_step_failures_occurred
    ON geek_publishing.step_failures (occurred_at);
