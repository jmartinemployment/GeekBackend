-- 0138_workspace_rbac_and_approvals.sql
-- Additive, idempotent schema for Milestone 1 Sprint 3:
--   1. geek_workspaces.workspace_members (multi-member RBAC + backfill of existing owners)
--   2. geek_publishing.approval_events (immutable approval/invalidation audit trail)
--   3. geek_publishing.draft_comments (inline review comments with resolution timestamp)
--   4. geek_publishing.client_review_links (opaque SHA-256 hashed external review links scoped to draft_ids)
--   5. content_creator.agent_run_drafts additive review_state vocabulary + validation_report/hash columns

-- 1. Workspace membership & roles
CREATE TABLE IF NOT EXISTS geek_workspaces.workspace_members (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    user_id uuid NOT NULL,
    role varchar(24) NOT NULL,
    invited_by_user_id uuid NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_workspace_members_workspace_user UNIQUE (workspace_id, user_id),
    CONSTRAINT ck_workspace_members_role CHECK (role IN ('owner', 'admin', 'editor', 'reviewer', 'client_guest'))
);

CREATE INDEX IF NOT EXISTS ix_workspace_members_user_id
    ON geek_workspaces.workspace_members (user_id, created_at ASC);

CREATE INDEX IF NOT EXISTS ix_workspace_members_workspace_id
    ON geek_workspaces.workspace_members (workspace_id, created_at ASC);

-- Backfill every existing workspace owner into workspace_members as 'owner'.
INSERT INTO geek_workspaces.workspace_members (workspace_id, user_id, role, invited_by_user_id)
SELECT id, owner_user_id, 'owner', owner_user_id
  FROM geek_workspaces.workspaces
ON CONFLICT (workspace_id, user_id) DO NOTHING;

-- 2. Immutable approval transition audit log
CREATE TABLE IF NOT EXISTS geek_publishing.approval_events (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    draft_id uuid NOT NULL REFERENCES content_creator.agent_run_drafts(id) ON DELETE CASCADE,
    from_state varchar(32) NOT NULL,
    to_state varchar(32) NOT NULL,
    actor_type varchar(32) NOT NULL,
    actor_user_id uuid NULL,
    actor_label text NOT NULL DEFAULT '',
    validation_content_hash text NULL,
    comment text NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_approval_events_actor_type CHECK (actor_type IN ('member', 'client_magic_link', 'system_guardrail'))
);

CREATE INDEX IF NOT EXISTS ix_approval_events_workspace_draft
    ON geek_publishing.approval_events (workspace_id, draft_id, created_at DESC);

-- 3. Draft review comments
CREATE TABLE IF NOT EXISTS geek_publishing.draft_comments (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    draft_id uuid NOT NULL REFERENCES content_creator.agent_run_drafts(id) ON DELETE CASCADE,
    author_user_id uuid NULL,
    author_display_name text NOT NULL,
    body text NOT NULL,
    resolved_at timestamptz NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_draft_comments_body CHECK (char_length(body) BETWEEN 1 AND 4000)
);

CREATE INDEX IF NOT EXISTS ix_draft_comments_workspace_draft
    ON geek_publishing.draft_comments (workspace_id, draft_id, created_at ASC);

-- 4. Scoped external client review magic links (stores SHA-256 token_hash only)
CREATE TABLE IF NOT EXISTS geek_publishing.client_review_links (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id uuid NOT NULL REFERENCES geek_workspaces.workspaces(id) ON DELETE CASCADE,
    token_hash text NOT NULL,
    draft_ids uuid[] NOT NULL,
    recipient_label text NOT NULL,
    expires_at timestamptz NOT NULL,
    revoked_at timestamptz NULL,
    created_by_user_id uuid NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ux_client_review_links_token_hash UNIQUE (token_hash)
);

CREATE INDEX IF NOT EXISTS ix_client_review_links_workspace_created
    ON geek_publishing.client_review_links (workspace_id, created_at DESC);

-- 5. Additive review states and deterministic validation report on agent_run_drafts
ALTER TABLE content_creator.agent_run_drafts ALTER COLUMN review_state TYPE varchar(32);

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_review_state;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_review_state
    CHECK (review_state IN ('waiting', 'in_review', 'changes_requested', 'rewriting', 'approved', 'stopped'));

ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS validation_report jsonb NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS validation_content_hash text NULL;
