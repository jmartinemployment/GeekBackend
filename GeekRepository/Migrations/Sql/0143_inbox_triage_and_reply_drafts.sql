-- 0143: Engagement & Reply Triage Agent, Brand Brain grounded reply drafts, and workspace AI consent gate.
--
-- Additive and idempotent. Reply drafts and triage rows never outlive their source comment
-- (expires_at <= source_message.text_expires_at: <= 48h LinkedIn org, <= 30d Meta/YouTube).

-- Workspace AI consent timestamp gating LLM triage and reply drafting deterministically.
ALTER TABLE geek_workspaces.workspaces ADD COLUMN IF NOT EXISTS ai_consent_accepted_at timestamptz NULL;

-- Ensure geek_publishing.inbox_messages carries a composite unique key on (workspace_id, id)
-- for workspace-scoped composite foreign keys from inbox_triage and inbox_reply_drafts.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
          FROM pg_constraint
         WHERE conrelid = 'geek_publishing.inbox_messages'::regclass
           AND conname = 'uq_inbox_messages_workspace_id'
    ) THEN
        ALTER TABLE geek_publishing.inbox_messages
            ADD CONSTRAINT uq_inbox_messages_workspace_id UNIQUE (workspace_id, id);
    END IF;
END $$;

-- ----- Inbox triage classifications -----

CREATE TABLE IF NOT EXISTS geek_publishing.inbox_triage (
    id                  uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id        uuid         NOT NULL,
    thread_id           uuid         NOT NULL,
    source_message_id   uuid         NOT NULL,
    intent              varchar(32)  NOT NULL,
    sentiment           varchar(16)  NOT NULL,
    risk_level          varchar(16)  NOT NULL,
    route_to_role       varchar(24)  NOT NULL,
    escalation_required boolean      NOT NULL DEFAULT false,
    escalation_reasons  text[]       NOT NULL DEFAULT '{}',
    model_used          varchar(120) NULL,
    status              varchar(24)  NOT NULL,
    status_reason       text         NULL,
    expires_at          timestamptz  NOT NULL,
    created_at          timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_inbox_triage_thread
        FOREIGN KEY (workspace_id, thread_id)
        REFERENCES geek_publishing.inbox_threads (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT fk_inbox_triage_message
        FOREIGN KEY (workspace_id, source_message_id)
        REFERENCES geek_publishing.inbox_messages (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT uq_inbox_triage_source_message
        UNIQUE (workspace_id, source_message_id),
    CONSTRAINT ck_inbox_triage_intent
        CHECK (intent IN ('lead_inquiry', 'product_question', 'praise', 'complaint', 'spam')),
    CONSTRAINT ck_inbox_triage_sentiment
        CHECK (sentiment IN ('positive', 'neutral', 'negative')),
    CONSTRAINT ck_inbox_triage_risk_level
        CHECK (risk_level IN ('low', 'medium', 'high')),
    CONSTRAINT ck_inbox_triage_route_to_role
        CHECK (route_to_role IN ('community', 'sales', 'support', 'owner', 'ignore')),
    CONSTRAINT ck_inbox_triage_status
        CHECK (status IN ('completed', 'blocked_policy', 'failed'))
);

CREATE INDEX IF NOT EXISTS ix_inbox_triage_thread_latest
    ON geek_publishing.inbox_triage (workspace_id, thread_id, created_at DESC);

CREATE INDEX IF NOT EXISTS ix_inbox_triage_expires
    ON geek_publishing.inbox_triage (expires_at);

-- ----- Brand Brain grounded reply drafts -----

CREATE TABLE IF NOT EXISTS geek_publishing.inbox_reply_drafts (
    id                      uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id            uuid         NOT NULL,
    thread_id               uuid         NOT NULL,
    triage_id               uuid         NOT NULL REFERENCES geek_publishing.inbox_triage (id) ON DELETE CASCADE,
    source_message_id       uuid         NOT NULL,
    option_index            smallint     NOT NULL,
    body_text               text         NOT NULL,
    cited_fact_ids          uuid[]       NOT NULL DEFAULT '{}',
    validation_passed       boolean      NOT NULL,
    validation_report       jsonb        NOT NULL,
    validation_content_hash varchar(128) NOT NULL,
    expires_at              timestamptz  NOT NULL,
    created_at              timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_inbox_reply_drafts_thread
        FOREIGN KEY (workspace_id, thread_id)
        REFERENCES geek_publishing.inbox_threads (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT fk_inbox_reply_drafts_message
        FOREIGN KEY (workspace_id, source_message_id)
        REFERENCES geek_publishing.inbox_messages (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT uq_inbox_reply_drafts_triage_option
        UNIQUE (triage_id, option_index),
    CONSTRAINT ck_inbox_reply_drafts_option_index
        CHECK (option_index BETWEEN 1 AND 2),
    CONSTRAINT ck_inbox_reply_drafts_validation_report
        CHECK (jsonb_typeof(validation_report) = 'object')
);

CREATE INDEX IF NOT EXISTS ix_inbox_reply_drafts_thread
    ON geek_publishing.inbox_reply_drafts (workspace_id, thread_id, created_at DESC);

CREATE INDEX IF NOT EXISTS ix_inbox_reply_drafts_expires
    ON geek_publishing.inbox_reply_drafts (expires_at);
