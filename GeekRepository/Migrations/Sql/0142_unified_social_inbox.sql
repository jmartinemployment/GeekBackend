-- 0142: Unified geek_publishing social inbox: threads, messages with explicit per-platform
-- retention timestamps (LinkedIn 48h text / 24h author; Meta & YouTube 30d), saved replies,
-- and immutable audit log.
--
-- Additive and idempotent. Composite FK to social_accounts cascades deletes on disconnect.

-- ----- Inbox threads -----

CREATE TABLE IF NOT EXISTS geek_publishing.inbox_threads (
    id                  uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id        uuid         NOT NULL REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    account_id          uuid         NOT NULL,
    platform            varchar(32)  NOT NULL,
    external_thread_id  varchar(255) NOT NULL,
    post_id             uuid         NULL,
    external_post_id    varchar(255) NULL,
    status              varchar(24)  NOT NULL DEFAULT 'open',
    assigned_to_user_id uuid         NULL,
    sla_due_at          timestamptz  NULL,
    sla_breached_at     timestamptz  NULL,
    locked_by_user_id   uuid         NULL,
    locked_until        timestamptz  NULL,
    last_message_at     timestamptz  NOT NULL,
    created_at          timestamptz  NOT NULL DEFAULT now(),
    updated_at          timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_inbox_threads_account
        FOREIGN KEY (workspace_id, account_id)
        REFERENCES geek_publishing.social_accounts (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT fk_inbox_threads_post
        FOREIGN KEY (workspace_id, post_id)
        REFERENCES geek_publishing.posts (workspace_id, id) ON DELETE SET NULL,
    CONSTRAINT uq_inbox_threads_workspace_id
        UNIQUE (workspace_id, id),
    CONSTRAINT uq_inbox_threads_account_external
        UNIQUE (workspace_id, account_id, external_thread_id),
    CONSTRAINT ck_inbox_threads_platform
        CHECK (platform IN ('facebook', 'instagram', 'linkedin_organization', 'youtube')),
    CONSTRAINT ck_inbox_threads_status
        CHECK (status IN ('open', 'pending_review', 'resolved', 'archived'))
);

CREATE INDEX IF NOT EXISTS ix_inbox_threads_workspace_queue
    ON geek_publishing.inbox_threads (workspace_id, status, last_message_at DESC);

CREATE INDEX IF NOT EXISTS ix_inbox_threads_workspace_assignee
    ON geek_publishing.inbox_threads (workspace_id, assigned_to_user_id)
    WHERE assigned_to_user_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_inbox_threads_sla_due
    ON geek_publishing.inbox_threads (status, sla_due_at)
    WHERE status IN ('open', 'pending_review')
      AND sla_due_at IS NOT NULL
      AND sla_breached_at IS NULL;

-- ----- Inbox messages (with explicit retention expiry timestamps) -----

CREATE TABLE IF NOT EXISTS geek_publishing.inbox_messages (
    id                  uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id        uuid         NOT NULL,
    thread_id           uuid         NOT NULL,
    external_message_id varchar(255) NOT NULL,
    direction           varchar(16)  NOT NULL,
    author_external_id  varchar(255) NULL,
    author_display_name varchar(255) NULL,
    author_headline     varchar(500) NULL,
    body_text           text         NULL,
    sent_by_user_id     uuid         NULL,
    created_at_platform timestamptz  NOT NULL,
    text_expires_at     timestamptz  NOT NULL,
    author_expires_at   timestamptz  NOT NULL,
    created_at          timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_inbox_messages_thread
        FOREIGN KEY (workspace_id, thread_id)
        REFERENCES geek_publishing.inbox_threads (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT uq_inbox_messages_external
        UNIQUE (workspace_id, thread_id, external_message_id),
    CONSTRAINT ck_inbox_messages_direction
        CHECK (direction IN ('inbound', 'outbound'))
);

CREATE INDEX IF NOT EXISTS ix_inbox_messages_thread_timeline
    ON geek_publishing.inbox_messages (workspace_id, thread_id, created_at_platform ASC, id ASC);

CREATE INDEX IF NOT EXISTS ix_inbox_messages_text_expiry
    ON geek_publishing.inbox_messages (text_expires_at)
    WHERE body_text IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_inbox_messages_author_expiry
    ON geek_publishing.inbox_messages (author_expires_at)
    WHERE author_display_name IS NOT NULL OR author_headline IS NOT NULL;

-- ----- Saved replies -----

CREATE TABLE IF NOT EXISTS geek_publishing.inbox_saved_replies (
    id                 uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id       uuid         NOT NULL REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    title              varchar(120) NOT NULL,
    body_text          text         NOT NULL,
    created_by_user_id uuid         NOT NULL,
    created_at         timestamptz  NOT NULL DEFAULT now(),
    updated_at         timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ck_inbox_saved_replies_title
        CHECK (char_length(btrim(title)) BETWEEN 1 AND 120),
    CONSTRAINT ck_inbox_saved_replies_body
        CHECK (char_length(btrim(body_text)) BETWEEN 1 AND 2000)
);

CREATE INDEX IF NOT EXISTS ix_inbox_saved_replies_workspace
    ON geek_publishing.inbox_saved_replies (workspace_id, updated_at DESC);

-- ----- Immutable inbox audit events -----

CREATE TABLE IF NOT EXISTS geek_publishing.inbox_audit_events (
    id            uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id  uuid        NOT NULL,
    thread_id     uuid        NOT NULL,
    actor_user_id uuid        NULL,
    action        varchar(32) NOT NULL,
    detail_json   jsonb       NOT NULL DEFAULT '{}'::jsonb,
    created_at    timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT fk_inbox_audit_events_thread
        FOREIGN KEY (workspace_id, thread_id)
        REFERENCES geek_publishing.inbox_threads (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT ck_inbox_audit_events_action
        CHECK (action IN ('assigned', 'unassigned', 'status_changed', 'reply_sent', 'sla_breached', 'retention_purged')),
    CONSTRAINT ck_inbox_audit_events_detail
        CHECK (jsonb_typeof(detail_json) = 'object')
);

CREATE INDEX IF NOT EXISTS ix_inbox_audit_events_thread
    ON geek_publishing.inbox_audit_events (workspace_id, thread_id, created_at DESC);
