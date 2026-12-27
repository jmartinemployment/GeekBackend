-- 0207: Isolated geek_aeo schema for Geek AEO v2 (sites, prompts, sweep_runs, sweep_results,
-- audit_snapshots, gap_actions, site_change_tags). Additive and idempotent.

CREATE SCHEMA IF NOT EXISTS geek_aeo;

CREATE TABLE IF NOT EXISTS geek_aeo.sites (
    id UUID PRIMARY KEY,
    owner_user_id TEXT NOT NULL,
    domain TEXT NOT NULL,
    brand_name TEXT NOT NULL,
    brand_variants JSONB NOT NULL DEFAULT '[]'::jsonb,
    competitors JSONB NOT NULL DEFAULT '[]'::jsonb,
    weekly_schedule_enabled BOOLEAN NOT NULL DEFAULT FALSE,
    weekly_schedule_day INTEGER,
    weekly_schedule_hour_utc INTEGER,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT uq_aeo_sites_owner_domain UNIQUE (owner_user_id, domain)
);

CREATE INDEX IF NOT EXISTS ix_aeo_sites_owner_user_id
    ON geek_aeo.sites (owner_user_id, created_at DESC);

CREATE TABLE IF NOT EXISTS geek_aeo.prompts (
    id UUID PRIMARY KEY,
    site_id UUID NOT NULL REFERENCES geek_aeo.sites (id) ON DELETE CASCADE,
    prompt_text TEXT NOT NULL,
    topic TEXT NOT NULL DEFAULT '',
    buying_stage TEXT NOT NULL DEFAULT '',
    target_url TEXT,
    source TEXT NOT NULL DEFAULT 'manual',
    is_active BOOLEAN NOT NULL DEFAULT TRUE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT uq_aeo_prompts_site_prompt_text UNIQUE (site_id, prompt_text)
);

CREATE INDEX IF NOT EXISTS ix_aeo_prompts_site_active
    ON geek_aeo.prompts (site_id, is_active, created_at ASC);

CREATE TABLE IF NOT EXISTS geek_aeo.sweep_runs (
    id UUID PRIMARY KEY,
    site_id UUID NOT NULL REFERENCES geek_aeo.sites (id) ON DELETE CASCADE,
    trigger_type TEXT NOT NULL DEFAULT 'manual',
    status TEXT NOT NULL DEFAULT 'queued',
    engines JSONB NOT NULL DEFAULT '[]'::jsonb,
    sample_count INTEGER NOT NULL DEFAULT 3,
    total_samples INTEGER NOT NULL DEFAULT 0,
    completed_samples INTEGER NOT NULL DEFAULT 0,
    failed_samples INTEGER NOT NULL DEFAULT 0,
    error_message TEXT,
    started_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    completed_at TIMESTAMPTZ
);

CREATE INDEX IF NOT EXISTS ix_aeo_sweep_runs_site_started
    ON geek_aeo.sweep_runs (site_id, started_at DESC);

CREATE INDEX IF NOT EXISTS ix_aeo_sweep_runs_status
    ON geek_aeo.sweep_runs (status);

CREATE TABLE IF NOT EXISTS geek_aeo.sweep_results (
    id UUID PRIMARY KEY,
    sweep_run_id UUID NOT NULL REFERENCES geek_aeo.sweep_runs (id) ON DELETE CASCADE,
    site_id UUID NOT NULL REFERENCES geek_aeo.sites (id) ON DELETE CASCADE,
    prompt_id UUID NOT NULL REFERENCES geek_aeo.prompts (id) ON DELETE CASCADE,
    engine TEXT NOT NULL,
    model TEXT NOT NULL,
    web_search_enabled BOOLEAN NOT NULL DEFAULT TRUE,
    conditions_hash TEXT NOT NULL,
    sample_index INTEGER NOT NULL,
    raw_answer TEXT NOT NULL DEFAULT '',
    cited_urls JSONB NOT NULL DEFAULT '[]'::jsonb,
    mentioned BOOLEAN NOT NULL DEFAULT FALSE,
    cited BOOLEAN NOT NULL DEFAULT FALSE,
    position INTEGER,
    competitor_mentions JSONB NOT NULL DEFAULT '[]'::jsonb,
    status TEXT NOT NULL DEFAULT 'completed',
    error_message TEXT,
    executed_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_aeo_sweep_results_run
    ON geek_aeo.sweep_results (sweep_run_id, executed_at ASC);

CREATE INDEX IF NOT EXISTS ix_aeo_sweep_results_site_conditions
    ON geek_aeo.sweep_results (site_id, conditions_hash, executed_at DESC);

CREATE TABLE IF NOT EXISTS geek_aeo.audit_snapshots (
    id UUID PRIMARY KEY,
    site_id UUID NOT NULL REFERENCES geek_aeo.sites (id) ON DELETE CASCADE,
    robots_allowed_bots JSONB NOT NULL DEFAULT '{}'::jsonb,
    pages_checked INTEGER NOT NULL DEFAULT 0,
    direct_answer_count INTEGER NOT NULL DEFAULT 0,
    faq_schema_count INTEGER NOT NULL DEFAULT 0,
    article_schema_count INTEGER NOT NULL DEFAULT 0,
    how_to_schema_count INTEGER NOT NULL DEFAULT 0,
    findings JSONB NOT NULL DEFAULT '[]'::jsonb,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_aeo_audit_snapshots_site_created
    ON geek_aeo.audit_snapshots (site_id, created_at DESC);

CREATE TABLE IF NOT EXISTS geek_aeo.gap_actions (
    id UUID PRIMARY KEY,
    site_id UUID NOT NULL REFERENCES geek_aeo.sites (id) ON DELETE CASCADE,
    prompt_id UUID REFERENCES geek_aeo.prompts (id) ON DELETE SET NULL,
    title TEXT NOT NULL,
    description TEXT NOT NULL DEFAULT '',
    target_url TEXT,
    priority TEXT NOT NULL DEFAULT 'medium',
    status TEXT NOT NULL DEFAULT 'open',
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_aeo_gap_actions_site_status
    ON geek_aeo.gap_actions (site_id, status, updated_at DESC);

CREATE TABLE IF NOT EXISTS geek_aeo.site_change_tags (
    id UUID PRIMARY KEY,
    site_id UUID NOT NULL REFERENCES geek_aeo.sites (id) ON DELETE CASCADE,
    tag_date DATE NOT NULL,
    category TEXT NOT NULL,
    title TEXT NOT NULL,
    notes TEXT,
    url TEXT,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_aeo_site_change_tags_site_date
    ON geek_aeo.site_change_tags (site_id, tag_date DESC, created_at DESC);
