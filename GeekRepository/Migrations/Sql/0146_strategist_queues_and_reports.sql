-- Sprint 12 (Milestone 4, Part 3): Performance Strategist reports, Smart Queues,
-- time slots, and evergreen recycling queue items.
-- Additive and idempotent.

CREATE TABLE IF NOT EXISTS geek_publishing.strategy_reports (
    id                      uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id            uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    period_start            date NOT NULL,
    period_end              date NOT NULL,
    precomputed_stats_json  jsonb NOT NULL CHECK (jsonb_typeof(precomputed_stats_json) = 'object'),
    top_lineages_json       jsonb NOT NULL CHECK (jsonb_typeof(top_lineages_json) = 'array'),
    recommendations_json    jsonb NOT NULL DEFAULT '[]'::jsonb CHECK (jsonb_typeof(recommendations_json) = 'array'),
    suppressed_cohort_count integer NOT NULL DEFAULT 0 CHECK (suppressed_cohort_count >= 0),
    model_used              varchar(120) NULL,
    status                  varchar(24) NOT NULL CHECK (status IN ('completed', 'insufficient_data', 'blocked_policy', 'failed')),
    status_reason           text NULL,
    created_at              timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS idx_strategy_reports_workspace_created
    ON geek_publishing.strategy_reports (workspace_id, created_at DESC);

CREATE TABLE IF NOT EXISTS geek_publishing.smart_queues (
    id                 uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id       uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    name               varchar(120) NOT NULL CHECK (length(btrim(name)) BETWEEN 1 AND 120),
    category           varchar(64) NOT NULL DEFAULT 'general' CHECK (length(btrim(category)) BETWEEN 1 AND 64),
    platform           varchar(32) NOT NULL CHECK (platform IN ('linkedin', 'facebook', 'instagram', 'youtube')),
    account_id         uuid NOT NULL,
    is_paused          boolean NOT NULL DEFAULT false,
    evergreen_enabled  boolean NOT NULL DEFAULT false,
    min_recycle_days   integer NOT NULL DEFAULT 30 CHECK (min_recycle_days BETWEEN 7 AND 365),
    time_zone          varchar(64) NOT NULL DEFAULT 'America/New_York' CHECK (length(btrim(time_zone)) BETWEEN 1 AND 64),
    created_at         timestamptz NOT NULL DEFAULT now(),
    updated_at         timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT fk_smart_queues_account
        FOREIGN KEY (workspace_id, account_id)
        REFERENCES geek_publishing.social_accounts (workspace_id, id)
        ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_smart_queues_workspace_updated
    ON geek_publishing.smart_queues (workspace_id, updated_at DESC);

CREATE TABLE IF NOT EXISTS geek_publishing.smart_queue_slots (
    id           uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    queue_id     uuid NOT NULL REFERENCES geek_publishing.smart_queues(id) ON DELETE CASCADE,
    day_of_week  smallint NOT NULL CHECK (day_of_week BETWEEN 0 AND 6),
    local_hour   smallint NOT NULL CHECK (local_hour BETWEEN 0 AND 23),
    local_minute smallint NOT NULL CHECK (local_minute IN (0, 15, 30, 45)),
    is_active    boolean NOT NULL DEFAULT true,
    CONSTRAINT uq_smart_queue_slots_time UNIQUE (queue_id, day_of_week, local_hour, local_minute)
);

CREATE INDEX IF NOT EXISTS idx_smart_queue_slots_queue
    ON geek_publishing.smart_queue_slots (workspace_id, queue_id, day_of_week, local_hour, local_minute);

CREATE TABLE IF NOT EXISTS geek_publishing.smart_queue_items (
    id                uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id      uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    queue_id          uuid NOT NULL REFERENCES geek_publishing.smart_queues(id) ON DELETE CASCADE,
    draft_id          uuid NOT NULL,
    position          integer NOT NULL CHECK (position >= 0),
    recycle_count     integer NOT NULL DEFAULT 0 CHECK (recycle_count >= 0),
    last_scheduled_at timestamptz NULL,
    status            varchar(24) NOT NULL DEFAULT 'queued' CHECK (status IN ('queued', 'scheduled', 'exhausted', 'removed')),
    created_at        timestamptz NOT NULL DEFAULT now(),
    updated_at        timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS idx_smart_queue_items_queue_pos
    ON geek_publishing.smart_queue_items (workspace_id, queue_id, position, created_at);

CREATE INDEX IF NOT EXISTS idx_smart_queue_items_recycle
    ON geek_publishing.smart_queue_items (workspace_id, status, last_scheduled_at)
    WHERE status = 'scheduled';
