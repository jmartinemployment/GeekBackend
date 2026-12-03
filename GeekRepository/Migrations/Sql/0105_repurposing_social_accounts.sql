-- 0105: Geek-Social-v2's connected accounts, and what a held post needs to be scheduled and published
-- (Geek-Social-v2/plans/multi-agent-repurposing-and-uploader.md, Step 6). The plan names this 0104; 0104 was taken by
-- geek_catering_jobs first.
--
--   * social_accounts: each tenant connects its own YouTube channel, Facebook Page, Instagram account and LinkedIn Page or
--     profile. Its tokens are ciphertext written by GeekAPI (each bound to its tenant and its platform account), never
--     readable here. One platform account belongs to one tenant: a second workspace connecting it is refused.
--   * held_posts gains the account it goes to; the platform's id for a Reel Meta has already been asked to prepare, and when
--     (so a restart never prepares it twice); the claim a sender holds while it sends; and the platform's id for the
--     published post.
--   * held_posts reference social_accounts by (tenant_id, account_id), as they reference workflows, so no post can name
--     another tenant's account. Deleting an account nulls only account_id. GeekAPI's disconnect first moves the account's
--     scheduled posts back to draft in the same transaction, so the "a scheduled post has an account" check never fails
--     partway; an account with a post being sent cannot be deleted at all (the "a post being sent has an account" check).
--   * An article or a video script is never published: it stays a draft.
--
-- Idempotent: every object is created IF NOT EXISTS, and each constraint is added only if absent.

CREATE TABLE IF NOT EXISTS geek_repurposing.social_accounts (
    id                  uuid          PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id           uuid          NOT NULL REFERENCES geek_repurposing.tenants (id) ON DELETE CASCADE,
    platform            varchar(32)   NOT NULL,
    platform_account_id varchar(255)  NOT NULL,
    display_name        varchar(255)  NOT NULL,
    access_token        text          NOT NULL,
    refresh_token       text          NULL,
    access_expires_at   timestamptz   NULL,
    refresh_expires_at  timestamptz   NULL,
    status              varchar(24)   NOT NULL DEFAULT 'connected',
    status_reason       text          NULL,
    connected_at        timestamptz   NOT NULL DEFAULT now(),
    updated_at          timestamptz   NOT NULL DEFAULT now(),

    CONSTRAINT uq_social_accounts_tenant_id UNIQUE (tenant_id, id),
    CONSTRAINT ck_social_accounts_platform CHECK (
        platform IN ('youtube', 'facebook', 'instagram', 'linkedin_organization', 'linkedin_member')),
    CONSTRAINT ck_social_accounts_status CHECK (status IN ('connected', 'needs_reconnect')),
    -- An account that must be connected again says why, and only such an account carries a reason.
    CONSTRAINT ck_social_accounts_reason CHECK (
        (status = 'needs_reconnect') = (status_reason IS NOT NULL AND length(btrim(status_reason)) > 0)),
    CONSTRAINT ck_social_accounts_account_id CHECK (length(btrim(platform_account_id)) > 0),
    CONSTRAINT ck_social_accounts_name CHECK (length(btrim(display_name)) > 0),
    CONSTRAINT ck_social_accounts_access_token CHECK (length(access_token) > 0),
    CONSTRAINT ck_social_accounts_refresh_token CHECK (refresh_token IS NULL OR length(refresh_token) > 0)
);

-- One platform account belongs to one tenant.
CREATE UNIQUE INDEX IF NOT EXISTS ux_social_accounts_platform_account
    ON geek_repurposing.social_accounts (platform, platform_account_id);

CREATE INDEX IF NOT EXISTS ix_social_accounts_tenant
    ON geek_repurposing.social_accounts (tenant_id, platform);

CREATE OR REPLACE TRIGGER trg_social_accounts_updated_at
    BEFORE UPDATE ON geek_repurposing.social_accounts
    FOR EACH ROW EXECUTE FUNCTION geek_repurposing.set_row_updated_at();

-- ----- Held posts: the account, the preparation, the claim, the published post -----

ALTER TABLE geek_repurposing.held_posts ADD COLUMN IF NOT EXISTS account_id uuid NULL;
ALTER TABLE geek_repurposing.held_posts ADD COLUMN IF NOT EXISTS platform_media_id varchar(255) NULL;
ALTER TABLE geek_repurposing.held_posts ADD COLUMN IF NOT EXISTS prepared_at timestamptz NULL;
ALTER TABLE geek_repurposing.held_posts ADD COLUMN IF NOT EXISTS claim_id varchar(64) NULL;
ALTER TABLE geek_repurposing.held_posts ADD COLUMN IF NOT EXISTS claimed_until timestamptz NULL;
ALTER TABLE geek_repurposing.held_posts ADD COLUMN IF NOT EXISTS platform_post_id varchar(255) NULL;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_held_posts_account_tenant') THEN
        ALTER TABLE geek_repurposing.held_posts
            ADD CONSTRAINT fk_held_posts_account_tenant
            FOREIGN KEY (tenant_id, account_id)
            REFERENCES geek_repurposing.social_accounts (tenant_id, id) ON DELETE SET NULL (account_id);
    END IF;

    -- A scheduled post has the account it goes to and its time.
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_held_posts_scheduled') THEN
        ALTER TABLE geek_repurposing.held_posts
            ADD CONSTRAINT ck_held_posts_scheduled CHECK (
                status <> 'scheduled' OR (account_id IS NOT NULL AND scheduled_for IS NOT NULL));
    END IF;

    -- A post being sent keeps its account, so an account cannot be deleted under a send.
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_held_posts_publishing_account') THEN
        ALTER TABLE geek_repurposing.held_posts
            ADD CONSTRAINT ck_held_posts_publishing_account CHECK (status <> 'publishing' OR account_id IS NOT NULL);
    END IF;

    -- A post being sent is held by one sender until a time, and only such a post is held.
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_held_posts_claim') THEN
        ALTER TABLE geek_repurposing.held_posts
            ADD CONSTRAINT ck_held_posts_claim CHECK (
                (status = 'publishing') = (claim_id IS NOT NULL AND claimed_until IS NOT NULL));
    END IF;

    -- An article or a video script is never published.
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_held_posts_unpublished_kinds') THEN
        ALTER TABLE geek_repurposing.held_posts
            ADD CONSTRAINT ck_held_posts_unpublished_kinds CHECK (
                post_type NOT IN ('article', 'short_script') OR status = 'draft');
    END IF;

    -- A Reel Meta was asked to prepare has Meta's id and when it was asked, together.
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_held_posts_prepared') THEN
        ALTER TABLE geek_repurposing.held_posts
            ADD CONSTRAINT ck_held_posts_prepared CHECK ((platform_media_id IS NULL) = (prepared_at IS NULL));
    END IF;

    -- Only a published post has the platform's id for it.
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_held_posts_platform_post') THEN
        ALTER TABLE geek_repurposing.held_posts
            ADD CONSTRAINT ck_held_posts_platform_post CHECK (platform_post_id IS NULL OR status = 'published');
    END IF;
END
$$;

-- The scheduler's start: every post waiting for its time or being sent.
CREATE INDEX IF NOT EXISTS ix_held_posts_scheduler
    ON geek_repurposing.held_posts (status, scheduled_for)
    WHERE status IN ('scheduled', 'publishing');

CREATE INDEX IF NOT EXISTS ix_held_posts_account
    ON geek_repurposing.held_posts (tenant_id, account_id)
    WHERE account_id IS NOT NULL;
