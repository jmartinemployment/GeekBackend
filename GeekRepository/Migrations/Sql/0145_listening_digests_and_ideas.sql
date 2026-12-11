-- 0145_listening_digests_and_ideas.sql
-- Additive & idempotent: workspace-scoped Trend & Social Listening Analyst digests
-- and evidence-backed content ideas queue (never stores raw crawl corpus or expired comment text).

CREATE TABLE IF NOT EXISTS geek_publishing.listening_digests (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    trigger_kind varchar(24) NOT NULL CHECK (trigger_kind IN ('crawl_diff', 'scheduled', 'manual')),
    period_start timestamptz NOT NULL,
    period_end timestamptz NOT NULL,
    input_signal_count integer NOT NULL DEFAULT 0,
    raw_cluster_count integer NOT NULL DEFAULT 0,
    deduplicated_count integer NOT NULL DEFAULT 0,
    rejected_count integer NOT NULL DEFAULT 0,
    model_used varchar(120) NULL,
    status varchar(24) NOT NULL CHECK (status IN ('completed', 'blocked_policy', 'no_signals', 'failed')),
    status_reason text NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_listening_digests_workspace_created
    ON geek_publishing.listening_digests (workspace_id, created_at DESC);

CREATE TABLE IF NOT EXISTS geek_publishing.content_ideas (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    digest_id uuid NULL REFERENCES geek_publishing.listening_digests(id) ON DELETE SET NULL,
    topic varchar(240) NOT NULL CHECK (length(btrim(topic)) BETWEEN 1 AND 240),
    recommended_angle text NOT NULL CHECK (length(btrim(recommended_angle)) BETWEEN 1 AND 2000),
    signal_count integer NOT NULL DEFAULT 1 CHECK (signal_count >= 1),
    relevance_score numeric(4, 3) NOT NULL CHECK (relevance_score BETWEEN 0 AND 1),
    urgency varchar(16) NOT NULL CHECK (urgency IN ('breaking', 'weekly', 'evergreen')),
    evidence_urls text[] NOT NULL DEFAULT '{}',
    suggested_formats text[] NOT NULL DEFAULT '{}',
    topic_fingerprint varchar(128) NOT NULL,
    status varchar(24) NOT NULL DEFAULT 'new' CHECK (status IN ('new', 'queued_for_run', 'dismissed', 'archived')),
    promoted_run_id uuid NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_content_ideas_workspace_status_created
    ON geek_publishing.content_ideas (workspace_id, status, created_at DESC);

CREATE INDEX IF NOT EXISTS ix_content_ideas_workspace_fingerprint
    ON geek_publishing.content_ideas (workspace_id, topic_fingerprint);
