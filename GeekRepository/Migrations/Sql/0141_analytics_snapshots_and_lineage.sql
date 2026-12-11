-- 0141: Normalized cross-platform analytics snapshots, single-shot metric sync schedules,
-- daily account metric snapshots, and deterministic post attribution for repurposing lineage ROI.
--
-- Additive and idempotent. Preserves geek_publishing.post_metrics (0132) intact so existing
-- callers continue working while new snapshots atomically keep post_metrics current.

-- Ensure geek_publishing.posts carries a composite unique key on (workspace_id, id)
-- for workspace-scoped composite foreign keys on analytics tables.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
          FROM pg_constraint
         WHERE conrelid = 'geek_publishing.posts'::regclass
           AND conname = 'uq_posts_workspace_id'
    ) THEN
        ALTER TABLE geek_publishing.posts
            ADD CONSTRAINT uq_posts_workspace_id UNIQUE (workspace_id, id);
    END IF;
END $$;

-- ----- Normalized post metric snapshots (checkpointed + manual) -----

CREATE TABLE IF NOT EXISTS geek_publishing.post_metric_snapshots (
    id                  uuid           PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id        uuid           NOT NULL,
    post_id             uuid           NOT NULL,
    checkpoint          varchar(16)    NOT NULL,
    platform            varchar(32)    NOT NULL,
    platform_post_id    varchar(255)   NOT NULL,
    impressions         integer        NULL,
    reach               integer        NULL,
    likes               integer        NULL,
    comments            integer        NULL,
    shares              integer        NULL,
    saves               integer        NULL,
    clicks              integer        NULL,
    video_views         integer        NULL,
    avg_watch_seconds   numeric(10, 2) NULL,
    engagement_rate_bps integer        NULL,
    note                text           NULL,
    fetched_at          timestamptz    NOT NULL DEFAULT now(),
    CONSTRAINT fk_post_metric_snapshots_post
        FOREIGN KEY (workspace_id, post_id)
        REFERENCES geek_publishing.posts (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT ck_post_metric_snapshots_checkpoint
        CHECK (checkpoint IN ('t_1h', 't_6h', 't_24h', 't_7d', 't_30d', 'manual')),
    CONSTRAINT ck_post_metric_snapshots_counts CHECK (
        (impressions IS NULL OR impressions >= 0)
        AND (reach IS NULL OR reach >= 0)
        AND (likes IS NULL OR likes >= 0)
        AND (comments IS NULL OR comments >= 0)
        AND (shares IS NULL OR shares >= 0)
        AND (saves IS NULL OR saves >= 0)
        AND (clicks IS NULL OR clicks >= 0)
        AND (video_views IS NULL OR video_views >= 0)
        AND (avg_watch_seconds IS NULL OR avg_watch_seconds >= 0)
        AND (engagement_rate_bps IS NULL OR engagement_rate_bps >= 0))
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_post_metric_snapshots_post_checkpoint
    ON geek_publishing.post_metric_snapshots (post_id, checkpoint)
    WHERE checkpoint <> 'manual';

CREATE INDEX IF NOT EXISTS ix_post_metric_snapshots_workspace_fetched
    ON geek_publishing.post_metric_snapshots (workspace_id, fetched_at DESC);

CREATE INDEX IF NOT EXISTS ix_post_metric_snapshots_post_fetched
    ON geek_publishing.post_metric_snapshots (workspace_id, post_id, fetched_at DESC);

-- ----- Single-shot metric sync schedules (Scheduler.cs, zero polling) -----

CREATE TABLE IF NOT EXISTS geek_publishing.metric_sync_schedules (
    id            uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id  uuid         NOT NULL,
    post_id       uuid         NOT NULL,
    checkpoint    varchar(16)  NOT NULL,
    due_at        timestamptz  NOT NULL,
    status        varchar(16)  NOT NULL DEFAULT 'queued',
    claim_id      varchar(64)  NULL,
    claimed_until timestamptz  NULL,
    error_message text         NULL,
    completed_at  timestamptz  NULL,
    created_at    timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT uq_metric_sync_schedules_post_checkpoint
        UNIQUE (post_id, checkpoint),
    CONSTRAINT fk_metric_sync_schedules_post
        FOREIGN KEY (workspace_id, post_id)
        REFERENCES geek_publishing.posts (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT ck_metric_sync_schedules_checkpoint
        CHECK (checkpoint IN ('t_1h', 't_6h', 't_24h', 't_7d', 't_30d')),
    CONSTRAINT ck_metric_sync_schedules_status
        CHECK (status IN ('queued', 'running', 'completed', 'failed', 'skipped'))
);

CREATE INDEX IF NOT EXISTS ix_metric_sync_schedules_due
    ON geek_publishing.metric_sync_schedules (status, due_at)
    WHERE status IN ('queued', 'running');

CREATE INDEX IF NOT EXISTS ix_metric_sync_schedules_workspace
    ON geek_publishing.metric_sync_schedules (workspace_id, due_at DESC);

-- ----- Account daily metric snapshots -----

CREATE TABLE IF NOT EXISTS geek_publishing.account_metric_snapshots (
    id              uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id    uuid         NOT NULL,
    account_id      uuid         NOT NULL,
    snapshot_day    date         NOT NULL,
    platform        varchar(32)  NOT NULL,
    followers_count integer      NULL,
    follower_delta  integer      NULL,
    profile_views   integer      NULL,
    fetched_at      timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT uq_account_metric_snapshots_day
        UNIQUE (workspace_id, account_id, snapshot_day),
    CONSTRAINT fk_account_metric_snapshots_account
        FOREIGN KEY (workspace_id, account_id)
        REFERENCES geek_publishing.social_accounts (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT ck_account_metric_snapshots_counts CHECK (
        (followers_count IS NULL OR followers_count >= 0)
        AND (profile_views IS NULL OR profile_views >= 0))
);

-- ----- Post attribution (UTM clicks, conversions, revenue) -----

CREATE TABLE IF NOT EXISTS geek_publishing.post_attribution (
    post_id       uuid         PRIMARY KEY,
    workspace_id  uuid         NOT NULL,
    utm_campaign  varchar(200) NULL,
    utm_content   varchar(200) NULL,
    clicks        bigint       NOT NULL DEFAULT 0,
    conversions   bigint       NOT NULL DEFAULT 0,
    revenue_cents bigint       NOT NULL DEFAULT 0,
    source        varchar(32)  NULL,
    updated_at    timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_post_attribution_post
        FOREIGN KEY (workspace_id, post_id)
        REFERENCES geek_publishing.posts (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT ck_post_attribution_counts CHECK (
        clicks >= 0 AND conversions >= 0 AND revenue_cents >= 0)
);

CREATE INDEX IF NOT EXISTS ix_post_attribution_workspace
    ON geek_publishing.post_attribution (workspace_id, updated_at DESC);
