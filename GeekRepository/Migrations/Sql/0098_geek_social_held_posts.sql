-- GeekSocial: a post held until its time.
--
-- A person writes a post once and picks a time. GeekAPI keeps one in-memory timer per held post and publishes it
-- when the timer fires; this table is the source of truth, and the timers are rebuilt from it at startup. One row
-- per post (held_posts) and one per account it goes to (held_post_targets), so one post can go everywhere and each
-- account has its own outcome. Idempotent.

CREATE TABLE IF NOT EXISTS geek_social.held_posts (
    id                uuid PRIMARY KEY,
    tenant_id         uuid        NOT NULL REFERENCES geek_social.tenants (id),
    actor_user_id     text        NOT NULL,
    text              text        NOT NULL,
    image_url         text        NULL,
    link_url          text        NULL,
    link_title        text        NULL,
    link_description  text        NULL,
    publish_at        timestamptz NOT NULL,
    status            text        NOT NULL,
    claimed_at        timestamptz NULL,
    created_at        timestamptz NOT NULL,
    finished_at       timestamptz NULL,
    CONSTRAINT ck_held_posts_status CHECK (status IN
        ('queued', 'processing', 'published', 'partly_published', 'failed', 'missed', 'cancelled')),
    -- Only a post someone has claimed carries a claim time.
    CONSTRAINT ck_held_posts_claim  CHECK (status <> 'queued' OR claimed_at IS NULL),
    -- A post still waiting or being sent is not finished; every other state is.
    CONSTRAINT ck_held_posts_finish CHECK ((status IN ('queued', 'processing')) = (finished_at IS NULL)),
    CONSTRAINT ck_held_posts_text   CHECK (length(btrim(text)) > 0)
);

CREATE TABLE IF NOT EXISTS geek_social.held_post_targets (
    id               uuid PRIMARY KEY,
    held_post_id     uuid        NOT NULL REFERENCES geek_social.held_posts (id) ON DELETE CASCADE,
    account_id       uuid        NOT NULL REFERENCES geek_social.social_accounts (id) ON DELETE CASCADE,
    platform         text        NOT NULL,
    kind             text        NOT NULL,
    status           text        NOT NULL,
    platform_post_id text        NULL,
    failure_code     text        NULL,
    failure_text     text        NULL,
    attempted_at     timestamptz NULL,
    CONSTRAINT ck_held_post_targets_platform CHECK (platform IN
        ('facebook', 'instagram', 'linkedin_organization', 'linkedin_member')),
    CONSTRAINT ck_held_post_targets_kind     CHECK (kind IN ('link', 'image', 'text')),
    CONSTRAINT ck_held_post_targets_status   CHECK (status IN
        ('queued', 'processing', 'published', 'refused', 'outcome_unknown', 'missed', 'cancelled')),
    -- A published target names the platform's post; no other target does.
    CONSTRAINT ck_held_post_targets_post_id  CHECK ((status = 'published') = (platform_post_id IS NOT NULL)),
    -- One target per account per post.
    CONSTRAINT ux_held_post_targets_account  UNIQUE (held_post_id, account_id)
);

-- Hydration at startup reads every queued post: one small partial index, never a scan of finished ones.
CREATE INDEX IF NOT EXISTS ix_held_posts_queued
    ON geek_social.held_posts (publish_at) WHERE status = 'queued';

-- Startup recovery reads only claims old enough to be dead.
CREATE INDEX IF NOT EXISTS ix_held_posts_processing
    ON geek_social.held_posts (claimed_at) WHERE status = 'processing';

-- The Scheduled panel lists one tenant's posts, newest first.
CREATE INDEX IF NOT EXISTS ix_held_posts_tenant_created
    ON geek_social.held_posts (tenant_id, created_at DESC);

CREATE INDEX IF NOT EXISTS ix_held_post_targets_post
    ON geek_social.held_post_targets (held_post_id);
