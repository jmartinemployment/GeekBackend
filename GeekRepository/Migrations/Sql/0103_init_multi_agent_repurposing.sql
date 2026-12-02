-- 0103: Geek-Social-v2's repurposing store (Geek-Social-v2/plans/multi-agent-repurposing-and-uploader.md, Step 1).
--
-- The directive's four tables (tenants, repurpose_workflows, workflow_step_logs, held_posts) in a schema of their own,
-- geek_repurposing, sharing nothing with geek_social, and each tenant's CTA library (ctas). What differs from the
-- directive's 0001 script, and why:
--
--   * Schema-qualified throughout, the trigger function included, so nothing of the same name in public is replaced.
--   * tenants.owner_user_id: GeekOAuth tokens carry no tenant claim, so the tenant is found from the token's sub.
--   * Tenant isolation is enforced by Postgres as well as by every query: workflows are UNIQUE (tenant_id, id), and step
--     logs and held posts reference them by (tenant_id, workflow_id), so no row can point at another tenant's workflow.
--     A held post outlives its workflow: ON DELETE SET NULL names workflow_id, so tenant_id is never nulled. That form
--     needs PostgreSQL 15 or newer, and the script refuses to run on an older server, as 0053 does.
--   * repurpose_workflows.rag_page_id: a rag_project run may start from one of the project's published long-form pages and
--     write the short pieces that link to it, or write a new article (Jeff, 2026-12-02: "Both"). Null is a new article.
--   * workflow_step_logs gains step (the phase it ran in), seq (its order, for a page catching up after the last one it
--     saw) and tool_calls (every tool an agent called: name, outcome, milliseconds).
--   * Checks that keep a state honest: a failed workflow, step log or post carries its error; a held workflow carries
--     its lock and lease and only a held one does; a finished log has its finish time and only a finished one does; a
--     post's kind fits its network.
--   * The article is a ContentDocument, kept as JSON in editorial_outputs, and turned into HTML only by GeekAPI's
--     SectionHtmlRenderer.
--
-- Idempotent: every object is created IF NOT EXISTS or replaced.

DO $$
BEGIN
    IF current_setting('server_version_num')::int < 150000 THEN
        RAISE EXCEPTION 'geek_repurposing needs PostgreSQL 15 or newer (ON DELETE SET NULL with a column list); this server is %', current_setting('server_version');
    END IF;
END
$$;

CREATE SCHEMA IF NOT EXISTS geek_repurposing;

CREATE OR REPLACE FUNCTION geek_repurposing.set_row_updated_at()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    NEW.updated_at = now();
    RETURN NEW;
END;
$$;

-- ----- Tenants: one per GeekOAuth user -----

CREATE TABLE IF NOT EXISTS geek_repurposing.tenants (
    id                  uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    owner_user_id       uuid         NOT NULL,
    name                varchar(255) NOT NULL,
    storage_quota_bytes bigint       NOT NULL DEFAULT 53687091200,
    created_at          timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ck_repurposing_tenants_name  CHECK (length(btrim(name)) > 0),
    CONSTRAINT ck_repurposing_tenants_quota CHECK (storage_quota_bytes > 0)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_repurposing_tenants_owner ON geek_repurposing.tenants (owner_user_id);

-- ----- Workflows -----

CREATE TABLE IF NOT EXISTS geek_repurposing.repurpose_workflows (
    id                uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id         uuid         NOT NULL REFERENCES geek_repurposing.tenants (id) ON DELETE CASCADE,

    source_type       varchar(16)  NOT NULL,
    rag_project_id    uuid         NULL,
    rag_angle         text         NULL,
    rag_page_id       uuid         NULL,
    source_media_id   uuid         NULL,
    source_text       text         NULL,
    source_title      varchar(255) NULL,

    status            varchar(24)  NOT NULL DEFAULT 'queued',
    current_step      varchar(32)  NOT NULL DEFAULT 'pending',

    content_brief     jsonb        NULL,
    editorial_outputs jsonb        NULL,
    video_outputs     jsonb        NULL,
    qa_report         jsonb        NULL,

    derived_media_ids uuid[]       NOT NULL DEFAULT '{}',

    failure_step      varchar(32)  NULL,
    error_message     text         NULL,
    worker_lock_id    varchar(64)  NULL,
    locked_until      timestamptz  NULL,

    created_at        timestamptz  NOT NULL DEFAULT now(),
    updated_at        timestamptz  NOT NULL DEFAULT now(),
    completed_at      timestamptz  NULL,

    CONSTRAINT ck_repurpose_workflows_source_type CHECK (source_type IN ('rag_project', 'video', 'text')),
    CONSTRAINT ck_repurpose_workflows_status CHECK (status IN ('queued', 'waiting_for_vps', 'in_progress', 'completed', 'failed')),
    CONSTRAINT ck_repurpose_workflows_current_step CHECK (current_step IN (
        'pending', 'vps_transcription', 'ingestion_agent', 'parallel_generation',
        'vps_ffmpeg_slicing', 'channel_qa_agent', 'planner_insertion', 'done')),
    CONSTRAINT ck_repurpose_workflows_failure_step CHECK (failure_step IS NULL OR failure_step IN (
        'pending', 'vps_transcription', 'ingestion_agent', 'parallel_generation',
        'vps_ffmpeg_slicing', 'channel_qa_agent', 'planner_insertion', 'done')),
    -- The directive's source rule: the type names which source is given.
    CONSTRAINT chk_repurpose_source_valid CHECK (
        (source_type = 'rag_project' AND rag_project_id IS NOT NULL) OR
        (source_type = 'video' AND source_media_id IS NOT NULL) OR
        (source_type = 'text' AND source_text IS NOT NULL AND length(btrim(source_text)) > 0)),
    -- A run starts from a project's page only on a project.
    CONSTRAINT ck_repurpose_workflows_rag_page CHECK (rag_page_id IS NULL OR source_type = 'rag_project'),
    -- A lock is a lock id and a lease together, and only a held workflow has one.
    CONSTRAINT ck_repurpose_workflows_lock CHECK ((worker_lock_id IS NULL) = (locked_until IS NULL)),
    CONSTRAINT ck_repurpose_workflows_held CHECK ((status = 'in_progress') = (worker_lock_id IS NOT NULL)),
    -- A failed workflow says where and why; never a bare failed.
    CONSTRAINT ck_repurpose_workflows_failed CHECK (
        status <> 'failed' OR (failure_step IS NOT NULL AND error_message IS NOT NULL AND length(btrim(error_message)) > 0)),
    -- A completed workflow is at done and has its completion time; nothing else has one.
    CONSTRAINT ck_repurpose_workflows_completed CHECK ((status = 'completed') = (completed_at IS NOT NULL)),
    CONSTRAINT ck_repurpose_workflows_done CHECK (status <> 'completed' OR current_step = 'done')
);

-- The key step logs and held posts reference, so neither can point at another tenant's workflow.
CREATE UNIQUE INDEX IF NOT EXISTS ux_repurpose_workflows_tenant_id
    ON geek_repurposing.repurpose_workflows (tenant_id, id);

-- The workflows page: one tenant's runs, newest first.
CREATE INDEX IF NOT EXISTS ix_repurpose_workflows_tenant_status
    ON geek_repurposing.repurpose_workflows (tenant_id, status, created_at DESC);

-- A worker's start reads only what it may claim or must watch.
CREATE INDEX IF NOT EXISTS ix_repurpose_workflows_recovery
    ON geek_repurposing.repurpose_workflows (status, locked_until)
    WHERE status IN ('queued', 'waiting_for_vps', 'in_progress');

-- The media server's sweep asks whether a file is still a source or a cut of a workflow that has not finished.
CREATE INDEX IF NOT EXISTS ix_repurpose_workflows_source_media
    ON geek_repurposing.repurpose_workflows (tenant_id, source_media_id)
    WHERE source_media_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_repurpose_workflows_derived_media
    ON geek_repurposing.repurpose_workflows USING gin (derived_media_ids);

CREATE OR REPLACE TRIGGER trg_repurpose_workflows_updated_at
    BEFORE UPDATE ON geek_repurposing.repurpose_workflows
    FOR EACH ROW EXECUTE FUNCTION geek_repurposing.set_row_updated_at();

-- ----- Step logs: one per agent run, the judge's included -----

CREATE TABLE IF NOT EXISTS geek_repurposing.workflow_step_logs (
    id                uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
    seq               bigint      GENERATED ALWAYS AS IDENTITY,
    workflow_id       uuid        NOT NULL,
    tenant_id         uuid        NOT NULL,

    step              varchar(32) NOT NULL,
    agent_name        varchar(48) NOT NULL,
    attempt_number    smallint    NOT NULL DEFAULT 1,
    status            varchar(16) NOT NULL DEFAULT 'started',

    input_payload     jsonb       NOT NULL,
    output_payload    jsonb       NULL,
    qa_critique       text        NULL,
    tool_calls        jsonb       NOT NULL DEFAULT '[]'::jsonb,

    model_used        varchar(64) NULL,
    prompt_tokens     int         NULL,
    completion_tokens int         NULL,
    duration_ms       int         NULL,
    error_details     text        NULL,

    started_at        timestamptz NOT NULL DEFAULT now(),
    finished_at       timestamptz NULL,

    CONSTRAINT fk_workflow_step_logs_workflow_tenant
        FOREIGN KEY (tenant_id, workflow_id)
        REFERENCES geek_repurposing.repurpose_workflows (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT ck_workflow_step_logs_status CHECK (status IN ('started', 'succeeded', 'failed')),
    CONSTRAINT ck_workflow_step_logs_step CHECK (step IN (
        'pending', 'vps_transcription', 'ingestion_agent', 'parallel_generation',
        'vps_ffmpeg_slicing', 'channel_qa_agent', 'planner_insertion', 'done')),
    CONSTRAINT ck_workflow_step_logs_agent CHECK (length(btrim(agent_name)) > 0),
    CONSTRAINT ck_workflow_step_logs_attempt CHECK (attempt_number >= 1),
    -- A finished log has its finish time; a running one has none.
    CONSTRAINT ck_workflow_step_logs_finished CHECK ((status = 'started') = (finished_at IS NULL)),
    CONSTRAINT ck_workflow_step_logs_failed CHECK (
        status <> 'failed' OR (error_details IS NOT NULL AND length(btrim(error_details)) > 0)),
    CONSTRAINT ck_workflow_step_logs_tool_calls CHECK (jsonb_typeof(tool_calls) = 'array'),
    CONSTRAINT ck_workflow_step_logs_counts CHECK (
        coalesce(prompt_tokens, 0) >= 0 AND coalesce(completion_tokens, 0) >= 0 AND coalesce(duration_ms, 0) >= 0)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_workflow_step_logs_seq
    ON geek_repurposing.workflow_step_logs (seq);

-- A workflow's timeline, in order, and the catch-up read after the last log a page saw.
CREATE INDEX IF NOT EXISTS ix_workflow_step_logs_workflow
    ON geek_repurposing.workflow_step_logs (tenant_id, workflow_id, seq);

-- Closing a workflow's open logs reads only the open ones.
CREATE INDEX IF NOT EXISTS ix_workflow_step_logs_open
    ON geek_repurposing.workflow_step_logs (workflow_id)
    WHERE status = 'started';

-- ----- Held posts: the planner's drafts, and posts on their way to a network -----

CREATE TABLE IF NOT EXISTS geek_repurposing.held_posts (
    id              uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id       uuid         NOT NULL REFERENCES geek_repurposing.tenants (id) ON DELETE CASCADE,
    workflow_id     uuid         NULL,
    platform        varchar(32)  NOT NULL,
    post_type       varchar(32)  NOT NULL,
    title           varchar(255) NULL,
    body_text       text         NOT NULL,
    media_id        uuid         NULL,
    carousel_slides jsonb        NULL,
    hashtags        jsonb        NULL,
    status          varchar(24)  NOT NULL DEFAULT 'draft',
    scheduled_for   timestamptz  NULL,
    published_at    timestamptz  NULL,
    error_message   text         NULL,
    created_at      timestamptz  NOT NULL DEFAULT now(),
    updated_at      timestamptz  NOT NULL DEFAULT now(),

    CONSTRAINT fk_held_posts_workflow_tenant
        FOREIGN KEY (tenant_id, workflow_id)
        REFERENCES geek_repurposing.repurpose_workflows (tenant_id, id) ON DELETE SET NULL (workflow_id),
    CONSTRAINT ck_held_posts_status CHECK (status IN ('draft', 'scheduled', 'publishing', 'published', 'failed')),
    CONSTRAINT ck_held_posts_platform CHECK (platform IN ('linkedin', 'youtube', 'facebook', 'instagram')),
    CONSTRAINT ck_held_posts_post_type CHECK (post_type IN (
        'article', 'authority_post', 'carousel_pdf', 'short_video', 'short_script')),
    -- Each kind of post goes to the networks that take it (HeldPostTypes.Fits holds the same pairs).
    CONSTRAINT ck_held_posts_platform_fits CHECK (
        (post_type IN ('article', 'authority_post', 'carousel_pdf') AND platform = 'linkedin') OR
        (post_type = 'short_script' AND platform = 'youtube') OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram'))),
    CONSTRAINT ck_held_posts_body CHECK (length(btrim(body_text)) > 0),
    -- A carousel has its slides, as a JSON array, and nothing else has slides.
    CONSTRAINT ck_held_posts_carousel CHECK (
        (post_type = 'carousel_pdf') = (carousel_slides IS NOT NULL)
        AND (carousel_slides IS NULL OR jsonb_typeof(carousel_slides) = 'array')),
    -- A LinkedIn post's tags, kept apart from its text and written as LinkedIn's hashtag template when it is sent; nothing else has tags.
    CONSTRAINT ck_held_posts_hashtags CHECK (
        hashtags IS NULL OR (post_type = 'authority_post' AND jsonb_typeof(hashtags) = 'array')),
    -- A Short is a file on the media server.
    CONSTRAINT ck_held_posts_short_video_media CHECK (post_type <> 'short_video' OR media_id IS NOT NULL),
    CONSTRAINT ck_held_posts_published CHECK ((status = 'published') = (published_at IS NOT NULL)),
    CONSTRAINT ck_held_posts_failed CHECK (
        status <> 'failed' OR (error_message IS NOT NULL AND length(btrim(error_message)) > 0))
);

-- The planner: one tenant's posts by status and time.
CREATE INDEX IF NOT EXISTS ix_held_posts_tenant_status
    ON geek_repurposing.held_posts (tenant_id, status, scheduled_for);

CREATE INDEX IF NOT EXISTS ix_held_posts_tenant_workflow
    ON geek_repurposing.held_posts (tenant_id, workflow_id)
    WHERE workflow_id IS NOT NULL;

-- The media server's sweep asks whether a post still holds a file.
CREATE INDEX IF NOT EXISTS ix_held_posts_media
    ON geek_repurposing.held_posts (tenant_id, media_id)
    WHERE media_id IS NOT NULL;

CREATE OR REPLACE TRIGGER trg_held_posts_updated_at
    BEFORE UPDATE ON geek_repurposing.held_posts
    FOR EACH ROW EXECUTE FUNCTION geek_repurposing.set_row_updated_at();

-- ----- CTA library: each tenant's calls to action, assessments among them -----
-- What a long-form article may link to (Jeff, 2026-12-02: long-form content links to assessments or CTAs; "a library of
-- CTA's"). The shape is v1's geek_social.content_ctas (0095): a label, what it is for, an absolute https address, and
-- whether it is offered now. A CTA is not referenced by id from anything: an article carries the address itself.

CREATE TABLE IF NOT EXISTS geek_repurposing.ctas (
    id          uuid          PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id   uuid          NOT NULL REFERENCES geek_repurposing.tenants (id) ON DELETE CASCADE,
    label       varchar(120)  NOT NULL,
    purpose     varchar(500)  NOT NULL,
    target_url  varchar(2048) NOT NULL,
    is_active   boolean       NOT NULL DEFAULT true,
    created_at  timestamptz   NOT NULL DEFAULT now(),
    updated_at  timestamptz   NOT NULL DEFAULT now(),
    CONSTRAINT ck_ctas_label      CHECK (length(btrim(label)) > 0),
    CONSTRAINT ck_ctas_purpose    CHECK (length(btrim(purpose)) > 0),
    CONSTRAINT ck_ctas_target_url CHECK (target_url LIKE 'https://_%')
);

-- The library one tenant offers now, and the whole of it.
CREATE INDEX IF NOT EXISTS ix_ctas_tenant_active
    ON geek_repurposing.ctas (tenant_id, is_active, label);

CREATE OR REPLACE TRIGGER trg_ctas_updated_at
    BEFORE UPDATE ON geek_repurposing.ctas
    FOR EACH ROW EXECUTE FUNCTION geek_repurposing.set_row_updated_at();
