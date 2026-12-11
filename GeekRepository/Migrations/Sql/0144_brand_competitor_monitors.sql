-- 0144_brand_competitor_monitors.sql
-- Additive & idempotent: workspace-scoped brand site and competitor domain monitors
-- for event-driven crawl scheduling and automatic stylometric brand voice refreshes.

CREATE TABLE IF NOT EXISTS geek_workspaces.brand_monitors (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    kind varchar(24) NOT NULL CHECK (kind IN ('brand_site', 'competitor')),
    label varchar(120) NOT NULL,
    seed_url varchar(1000) NOT NULL,
    cadence varchar(24) NOT NULL DEFAULT 'weekly' CHECK (cadence IN ('weekly', 'biweekly', 'monthly')),
    is_active boolean NOT NULL DEFAULT true,
    last_crawl_run_id uuid NULL,
    last_crawled_at timestamptz NULL,
    next_due_at timestamptz NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE (workspace_id, kind, seed_url)
);

CREATE INDEX IF NOT EXISTS ix_brand_monitors_workspace_active
    ON geek_workspaces.brand_monitors (workspace_id, is_active, created_at DESC);

CREATE INDEX IF NOT EXISTS ix_brand_monitors_seed_kind_active
    ON geek_workspaces.brand_monitors (seed_url, kind)
    WHERE is_active = true;
