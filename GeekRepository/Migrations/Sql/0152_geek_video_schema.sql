-- 0152: Geek-Video multi-tenant schema, FORCE ROW LEVEL SECURITY, and worker/public SECURITY DEFINER functions (Track P1.1).
--
-- Mirrors 0148_geek_catering_tenancy.sql: every tenant table carries workspace_id and enforces FORCE ROW LEVEL SECURITY
-- under the NOLOGIN NOSUPERUSER NOBYPASSRLS role geek_video_app. Pre-login custom-domain theme lookup and cross-workspace
-- worker render job claiming/completion run through narrow SECURITY DEFINER functions with search_path pinned to
-- pg_catalog, geek_video.

CREATE SCHEMA IF NOT EXISTS geek_video;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'geek_video_app') THEN
        CREATE ROLE geek_video_app NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOINHERIT;
    END IF;
END
$$;

GRANT geek_video_app TO CURRENT_USER;
GRANT USAGE ON SCHEMA geek_video TO geek_video_app;

-- 1. White-label tenant brand & default render settings
CREATE TABLE IF NOT EXISTS geek_video.tenant_brands (
    workspace_id       uuid        PRIMARY KEY REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    slug               text        NOT NULL,
    custom_domain      text        NULL,
    app_name           text        NOT NULL,
    logo_media_id      uuid        NULL,
    favicon_media_id   uuid        NULL,
    watermark_media_id uuid        NULL,
    theme_tokens_json  jsonb       NOT NULL DEFAULT '{}'::jsonb,
    default_voice_id   text        NOT NULL DEFAULT 'am_mark',
    default_fps        integer     NOT NULL DEFAULT 24,
    default_resolution text        NOT NULL DEFAULT '1920x1080',
    brand_assets_json  jsonb       NOT NULL DEFAULT '{}'::jsonb,
    updated_at         timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_tenant_brands_slug UNIQUE (slug),
    CONSTRAINT ck_tenant_brands_slug CHECK (slug ~ '^[a-z0-9]([a-z0-9-]{0,40}[a-z0-9])?$'),
    CONSTRAINT uq_tenant_brands_custom_domain UNIQUE (custom_domain),
    CONSTRAINT ck_tenant_brands_custom_domain CHECK (custom_domain IS NULL OR (custom_domain = lower(custom_domain) AND custom_domain !~ '[:/\s]')),
    CONSTRAINT ck_tenant_brands_app_name CHECK (char_length(btrim(app_name)) BETWEEN 1 AND 120),
    CONSTRAINT ck_tenant_brands_theme_tokens CHECK (jsonb_typeof(theme_tokens_json) = 'object'),
    CONSTRAINT ck_tenant_brands_brand_assets CHECK (jsonb_typeof(brand_assets_json) = 'object'),
    CONSTRAINT ck_tenant_brands_fps CHECK (default_fps > 0 AND default_fps <= 120)
);

-- 2. Video projects
CREATE TABLE IF NOT EXISTS geek_video.video_projects (
    id                 uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id       uuid        NOT NULL REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    source_type        text        NOT NULL,
    rag_project_id     uuid        NULL,
    source_page_id     text        NULL,
    source_url         text        NULL,
    source_title       text        NOT NULL,
    content_angle      text        NOT NULL DEFAULT 'tool_overview',
    status             text        NOT NULL DEFAULT 'draft',
    version            integer     NOT NULL DEFAULT 1,
    long_form_media_id uuid        NULL,
    thumbnail_media_id uuid        NULL,
    duration_ms        integer     NULL,
    local_project_path text        NULL,
    youtube_draft_id   uuid        NULL,
    youtube_post_id    uuid        NULL,
    youtube_url        text        NULL,
    created_by_user_id uuid        NULL,
    created_at         timestamptz NOT NULL DEFAULT now(),
    updated_at         timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_video_projects_workspace_id UNIQUE (workspace_id, id),
    CONSTRAINT ck_video_projects_source_type CHECK (source_type IN ('site_page', 'rag_project', 'script', 'uploaded_video', 'news_article')),
    CONSTRAINT ck_video_projects_content_angle CHECK (content_angle IN ('tool_overview', 'problem', 'prize', 'news')),
    CONSTRAINT ck_video_projects_status CHECK (status IN ('draft', 'scripting', 'storyboard_ready', 'queued', 'rendering', 'rendered', 'failed', 'demo_preview_only')),
    CONSTRAINT ck_video_projects_source_title CHECK (char_length(btrim(source_title)) BETWEEN 1 AND 300),
    CONSTRAINT ck_video_projects_version CHECK (version >= 1),
    CONSTRAINT ck_video_projects_duration CHECK (duration_ms IS NULL OR duration_ms >= 0)
);

CREATE INDEX IF NOT EXISTS ix_video_projects_workspace_updated
    ON geek_video.video_projects (workspace_id, updated_at DESC, id);

CREATE INDEX IF NOT EXISTS ix_video_projects_workspace_status
    ON geek_video.video_projects (workspace_id, status);

-- 3. Video storyboards (one per project, optimistic concurrency on version)
CREATE TABLE IF NOT EXISTS geek_video.video_storyboards (
    id                    uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id          uuid        NOT NULL REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    video_project_id      uuid        NOT NULL,
    title                 text        NOT NULL,
    description           text        NOT NULL DEFAULT '',
    tags_json             jsonb       NOT NULL DEFAULT '[]'::jsonb,
    voice_id              text        NOT NULL DEFAULT 'am_mark',
    canvas_color          text        NOT NULL DEFAULT '#0b162a',
    aspect_ratio          text        NOT NULL DEFAULT '16:9',
    fps                   integer     NOT NULL DEFAULT 24,
    scenes_json           jsonb       NOT NULL DEFAULT '[]'::jsonb,
    guardrail_report_json jsonb       NOT NULL DEFAULT '{}'::jsonb,
    version               integer     NOT NULL DEFAULT 1,
    updated_at            timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT fk_video_storyboards_project FOREIGN KEY (workspace_id, video_project_id) REFERENCES geek_video.video_projects (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT uq_video_storyboards_project UNIQUE (video_project_id),
    CONSTRAINT ck_video_storyboards_title CHECK (char_length(btrim(title)) BETWEEN 1 AND 300),
    CONSTRAINT ck_video_storyboards_tags CHECK (jsonb_typeof(tags_json) = 'array'),
    CONSTRAINT ck_video_storyboards_scenes CHECK (jsonb_typeof(scenes_json) = 'array'),
    CONSTRAINT ck_video_storyboards_guardrail_report CHECK (jsonb_typeof(guardrail_report_json) = 'object'),
    CONSTRAINT ck_video_storyboards_aspect_ratio CHECK (aspect_ratio IN ('16:9', '9:16', '1:1', '4:5')),
    CONSTRAINT ck_video_storyboards_fps CHECK (fps > 0 AND fps <= 120),
    CONSTRAINT ck_video_storyboards_version CHECK (version >= 1)
);

CREATE INDEX IF NOT EXISTS ix_video_storyboards_workspace_project
    ON geek_video.video_storyboards (workspace_id, video_project_id);

-- 4. Video Shorts (native 9:16 re-assembly or uploaded_video crops)
CREATE TABLE IF NOT EXISTS geek_video.video_shorts (
    id                 uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id       uuid        NOT NULL REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    video_project_id   uuid        NOT NULL,
    title              text        NOT NULL,
    hook_text          text        NOT NULL DEFAULT '',
    source_mode        text        NOT NULL DEFAULT 'native_scenes',
    scene_ids_json     jsonb       NOT NULL DEFAULT '[]'::jsonb,
    start_ms           integer     NULL,
    end_ms             integer     NULL,
    crop_mode          text        NOT NULL DEFAULT 'native_vertical',
    caption_style      text        NOT NULL DEFAULT 'word_highlight',
    cta_text           text        NULL,
    local_project_path text        NULL,
    output_media_id    uuid        NULL,
    thumbnail_media_id uuid        NULL,
    status             text        NOT NULL DEFAULT 'planned',
    created_at         timestamptz NOT NULL DEFAULT now(),
    updated_at         timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_video_shorts_workspace_id UNIQUE (workspace_id, id),
    CONSTRAINT fk_video_shorts_project FOREIGN KEY (workspace_id, video_project_id) REFERENCES geek_video.video_projects (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT ck_video_shorts_title CHECK (char_length(btrim(title)) BETWEEN 1 AND 300),
    CONSTRAINT ck_video_shorts_source_mode CHECK (source_mode IN ('native_scenes', 'video_crop')),
    CONSTRAINT ck_video_shorts_crop_mode CHECK (crop_mode IN ('native_vertical', 'center_reframe', 'branded_split')),
    CONSTRAINT ck_video_shorts_status CHECK (status IN ('planned', 'queued', 'rendering', 'rendered', 'source_changed', 'failed')),
    CONSTRAINT ck_video_shorts_scene_ids CHECK (jsonb_typeof(scene_ids_json) = 'array'),
    CONSTRAINT ck_video_shorts_range CHECK ((start_ms IS NULL AND end_ms IS NULL) OR (start_ms IS NOT NULL AND end_ms IS NOT NULL AND start_ms >= 0 AND end_ms > start_ms))
);

CREATE INDEX IF NOT EXISTS ix_video_shorts_workspace_project
    ON geek_video.video_shorts (workspace_id, video_project_id, created_at, id);

-- 5. Render jobs (dispatched via SignalR, claimed/extended/completed via SECURITY DEFINER functions)
CREATE TABLE IF NOT EXISTS geek_video.render_jobs (
    id                 uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id       uuid        NOT NULL REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    video_project_id   uuid        NOT NULL,
    video_short_id     uuid        NULL,
    job_type           text        NOT NULL,
    render_spec_json   jsonb       NOT NULL,
    status             text        NOT NULL DEFAULT 'queued',
    progress_pct       integer     NOT NULL DEFAULT 0,
    worker_id          text        NULL,
    lease_expires_at   timestamptz NULL,
    local_project_path text        NULL,
    output_media_id    uuid        NULL,
    thumbnail_media_id uuid        NULL,
    error_message      text        NULL,
    created_at         timestamptz NOT NULL DEFAULT now(),
    updated_at         timestamptz NOT NULL DEFAULT now(),
    completed_at       timestamptz NULL,
    CONSTRAINT fk_render_jobs_project FOREIGN KEY (workspace_id, video_project_id) REFERENCES geek_video.video_projects (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT fk_render_jobs_short FOREIGN KEY (workspace_id, video_short_id) REFERENCES geek_video.video_shorts (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT ck_render_jobs_job_type CHECK (job_type IN ('long_form', 'short_repurpose', 're_export', 'preview_frame')),
    CONSTRAINT ck_render_jobs_status CHECK (status IN ('queued', 'claimed', 'generating_speech', 'assembling', 'exporting', 'uploading', 'ready', 'failed', 'cancelled')),
    CONSTRAINT ck_render_jobs_progress_pct CHECK (progress_pct BETWEEN 0 AND 100),
    CONSTRAINT ck_render_jobs_render_spec CHECK (jsonb_typeof(render_spec_json) = 'object'),
    CONSTRAINT ck_render_jobs_short_target CHECK ((job_type = 'short_repurpose' AND video_short_id IS NOT NULL) OR (job_type <> 'short_repurpose'))
);

CREATE INDEX IF NOT EXISTS ix_render_jobs_workspace_project
    ON geek_video.render_jobs (workspace_id, video_project_id, created_at DESC, id);

CREATE INDEX IF NOT EXISTS ix_render_jobs_claimable
    ON geek_video.render_jobs (created_at ASC, id ASC)
    WHERE status = 'queued';

CREATE INDEX IF NOT EXISTS ix_render_jobs_active_leases
    ON geek_video.render_jobs (lease_expires_at ASC)
    WHERE status IN ('claimed', 'generating_speech', 'assembling', 'exporting', 'uploading');

-- Strict FORCE ROW LEVEL SECURITY across all 5 tables
DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY[
        'tenant_brands',
        'video_projects',
        'video_storyboards',
        'video_shorts',
        'render_jobs'
    ]
    LOOP
        EXECUTE format('ALTER TABLE geek_video.%I ENABLE ROW LEVEL SECURITY', tbl);
        EXECUTE format('ALTER TABLE geek_video.%I FORCE ROW LEVEL SECURITY', tbl);
        EXECUTE format('DROP POLICY IF EXISTS tenant_isolation ON geek_video.%I', tbl);
        EXECUTE format(
            'CREATE POLICY tenant_isolation ON geek_video.%I '
            'USING (workspace_id = nullif(current_setting(''app.workspace_id'', true), '''')::uuid) '
            'WITH CHECK (workspace_id = nullif(current_setting(''app.workspace_id'', true), '''')::uuid)',
            tbl);
        EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON geek_video.%I TO geek_video_app', tbl);
    END LOOP;
END
$$;

ALTER DEFAULT PRIVILEGES IN SCHEMA geek_video GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO geek_video_app;

-- Narrow SECURITY DEFINER functions (search_path pinned to pg_catalog, geek_video)

CREATE OR REPLACE FUNCTION geek_video.resolve_tenant_brand_by_host(p_host text)
RETURNS TABLE (
    workspace_id      uuid,
    slug              text,
    app_name          text,
    logo_media_id     uuid,
    favicon_media_id  uuid,
    theme_tokens_json jsonb
)
LANGUAGE plpgsql
STABLE
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_host text;
BEGIN
    v_host := lower(btrim(coalesce(p_host, '')));
    IF position(':' IN v_host) > 0 THEN
        v_host := split_part(v_host, ':', 1);
    END IF;
    v_host := rtrim(v_host, '.');

    IF v_host = '' OR v_host ~ '[[:space:]/]' THEN
        RETURN;
    END IF;

    RETURN QUERY
    SELECT tb.workspace_id,
           tb.slug,
           tb.app_name,
           tb.logo_media_id,
           tb.favicon_media_id,
           tb.theme_tokens_json
      FROM geek_video.tenant_brands tb
     WHERE tb.custom_domain = v_host
        OR v_host = tb.slug || '.geek-video.geekatyourspot.com'
     ORDER BY CASE WHEN tb.custom_domain = v_host THEN 0 ELSE 1 END
     LIMIT 1;
END;
$$;

CREATE OR REPLACE FUNCTION geek_video.get_render_job_for_worker(p_job_id uuid)
RETURNS SETOF geek_video.render_jobs
LANGUAGE sql
STABLE
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
    SELECT *
      FROM geek_video.render_jobs
     WHERE id = p_job_id;
$$;

CREATE OR REPLACE FUNCTION geek_video.claim_next_render_job(p_worker_id text, p_lease_seconds integer)
RETURNS SETOF geek_video.render_jobs
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_worker        text := btrim(coalesce(p_worker_id, ''));
    v_lease_seconds integer := GREATEST(15, LEAST(coalesce(p_lease_seconds, 180), 3600));
    v_now           timestamptz := pg_catalog.clock_timestamp();
    v_job_id        uuid;
    v_job           geek_video.render_jobs%ROWTYPE;
BEGIN
    IF v_worker = '' THEN
        RAISE EXCEPTION 'worker_id is required';
    END IF;

    SELECT rj.id
      INTO v_job_id
      FROM geek_video.render_jobs rj
     WHERE rj.status = 'queued'
        OR (
            rj.status IN ('claimed', 'generating_speech', 'assembling', 'exporting', 'uploading')
            AND (rj.lease_expires_at IS NULL OR rj.lease_expires_at <= v_now)
        )
     ORDER BY rj.created_at ASC, rj.id ASC
       FOR UPDATE SKIP LOCKED
     LIMIT 1;

    IF v_job_id IS NULL THEN
        RETURN;
    END IF;

    UPDATE geek_video.render_jobs
       SET status = 'claimed',
           worker_id = v_worker,
           lease_expires_at = v_now + pg_catalog.make_interval(secs => v_lease_seconds),
           error_message = NULL,
           updated_at = v_now
     WHERE id = v_job_id
    RETURNING * INTO v_job;

    IF v_job.video_short_id IS NOT NULL THEN
        UPDATE geek_video.video_shorts
           SET status = 'rendering',
               updated_at = v_now
         WHERE id = v_job.video_short_id
           AND status IN ('planned', 'queued', 'source_changed', 'failed');
    ELSIF v_job.job_type IN ('long_form', 're_export') THEN
        UPDATE geek_video.video_projects
           SET status = 'rendering',
               updated_at = v_now
         WHERE id = v_job.video_project_id
           AND status IN ('draft', 'scripting', 'storyboard_ready', 'queued', 'rendered', 'failed');
    END IF;

    RETURN NEXT v_job;
END;
$$;

CREATE OR REPLACE FUNCTION geek_video.claim_render_job(p_job_id uuid, p_worker_id text, p_lease_seconds integer)
RETURNS SETOF geek_video.render_jobs
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_worker        text := btrim(coalesce(p_worker_id, ''));
    v_lease_seconds integer := GREATEST(15, LEAST(coalesce(p_lease_seconds, 180), 3600));
    v_now           timestamptz := pg_catalog.clock_timestamp();
    v_job           geek_video.render_jobs%ROWTYPE;
    v_next_status   text;
BEGIN
    IF v_worker = '' THEN
        RAISE EXCEPTION 'worker_id is required';
    END IF;

    SELECT *
      INTO v_job
      FROM geek_video.render_jobs
     WHERE id = p_job_id
       FOR UPDATE;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    IF NOT (
        v_job.status = 'queued'
        OR (
            v_job.status IN ('claimed', 'generating_speech', 'assembling', 'exporting', 'uploading')
            AND (v_job.lease_expires_at IS NULL OR v_job.lease_expires_at <= v_now OR v_job.worker_id = v_worker)
        )
    ) THEN
        RETURN;
    END IF;

    v_next_status := CASE
        WHEN v_job.worker_id = v_worker AND v_job.status IN ('generating_speech', 'assembling', 'exporting', 'uploading')
            THEN v_job.status
        ELSE 'claimed'
    END;

    UPDATE geek_video.render_jobs
       SET status = v_next_status,
           worker_id = v_worker,
           lease_expires_at = v_now + pg_catalog.make_interval(secs => v_lease_seconds),
           error_message = NULL,
           updated_at = v_now
     WHERE id = p_job_id
    RETURNING * INTO v_job;

    IF v_job.video_short_id IS NOT NULL THEN
        UPDATE geek_video.video_shorts
           SET status = 'rendering',
               updated_at = v_now
         WHERE id = v_job.video_short_id
           AND status IN ('planned', 'queued', 'source_changed', 'failed');
    ELSIF v_job.job_type IN ('long_form', 're_export') THEN
        UPDATE geek_video.video_projects
           SET status = 'rendering',
               updated_at = v_now
         WHERE id = v_job.video_project_id
           AND status IN ('draft', 'scripting', 'storyboard_ready', 'queued', 'rendered', 'failed');
    END IF;

    RETURN NEXT v_job;
END;
$$;

CREATE OR REPLACE FUNCTION geek_video.extend_render_job_lease(
    p_job_id         uuid,
    p_worker_id      text,
    p_extend_seconds integer,
    p_status         text DEFAULT NULL,
    p_progress_pct   integer DEFAULT NULL
)
RETURNS SETOF geek_video.render_jobs
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_worker         text := btrim(coalesce(p_worker_id, ''));
    v_extend_seconds integer := GREATEST(15, LEAST(coalesce(p_extend_seconds, 180), 3600));
    v_now            timestamptz := pg_catalog.clock_timestamp();
    v_job            geek_video.render_jobs%ROWTYPE;
BEGIN
    IF v_worker = '' THEN
        RAISE EXCEPTION 'worker_id is required';
    END IF;

    IF p_status IS NOT NULL AND p_status NOT IN ('claimed', 'generating_speech', 'assembling', 'exporting', 'uploading') THEN
        RAISE EXCEPTION 'invalid active job status: %', p_status;
    END IF;

    IF p_progress_pct IS NOT NULL AND (p_progress_pct < 0 OR p_progress_pct > 100) THEN
        RAISE EXCEPTION 'progress_pct must be between 0 and 100';
    END IF;

    SELECT *
      INTO v_job
      FROM geek_video.render_jobs
     WHERE id = p_job_id
       FOR UPDATE;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    IF v_job.worker_id IS DISTINCT FROM v_worker
       OR v_job.status NOT IN ('claimed', 'generating_speech', 'assembling', 'exporting', 'uploading') THEN
        RETURN;
    END IF;

    UPDATE geek_video.render_jobs
       SET lease_expires_at = v_now + pg_catalog.make_interval(secs => v_extend_seconds),
           status = coalesce(p_status, status),
           progress_pct = coalesce(p_progress_pct, progress_pct),
           updated_at = v_now
     WHERE id = p_job_id
    RETURNING * INTO v_job;

    RETURN NEXT v_job;
END;
$$;

CREATE OR REPLACE FUNCTION geek_video.complete_render_job(
    p_job_id             uuid,
    p_worker_id          text,
    p_output_media_id    uuid,
    p_thumbnail_media_id uuid,
    p_duration_ms        integer,
    p_local_project_path text
)
RETURNS SETOF geek_video.render_jobs
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_worker                 text := btrim(coalesce(p_worker_id, ''));
    v_now                    timestamptz := pg_catalog.clock_timestamp();
    v_job                    geek_video.render_jobs%ROWTYPE;
    v_prev_long_form_media_id uuid;
    v_clean_local_path       text := nullif(btrim(coalesce(p_local_project_path, '')), '');
BEGIN
    IF v_worker = '' THEN
        RAISE EXCEPTION 'worker_id is required'
            USING ERRCODE = '22023';
    END IF;

    IF p_duration_ms IS NOT NULL AND p_duration_ms < 0 THEN
        RAISE EXCEPTION 'duration_ms cannot be negative'
            USING ERRCODE = '22023';
    END IF;

    IF p_output_media_id = '00000000-0000-0000-0000-000000000000'::uuid THEN
        RAISE EXCEPTION 'output_media_id cannot be an empty uuid'
            USING ERRCODE = '22023';
    END IF;

    IF p_thumbnail_media_id = '00000000-0000-0000-0000-000000000000'::uuid THEN
        RAISE EXCEPTION 'thumbnail_media_id cannot be an empty uuid'
            USING ERRCODE = '22023';
    END IF;

    SELECT *
      INTO v_job
      FROM geek_video.render_jobs
     WHERE id = p_job_id
       FOR UPDATE;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    -- Accept completion whenever worker_id matches (even if lease_expires_at momentarily lapsed without another worker reclaiming)
    IF v_job.worker_id IS DISTINCT FROM v_worker
       OR v_job.status IN ('ready', 'cancelled', 'failed', 'queued') THEN
        RETURN;
    END IF;

    IF v_job.job_type IN ('long_form', 'short_repurpose', 're_export')
       AND p_output_media_id IS NULL THEN
        RAISE EXCEPTION 'output_media_id is required for % render jobs', v_job.job_type
            USING ERRCODE = '22023';
    END IF;

    UPDATE geek_video.render_jobs
       SET status = 'ready',
           progress_pct = 100,
           output_media_id = p_output_media_id,
           thumbnail_media_id = coalesce(p_thumbnail_media_id, thumbnail_media_id),
           local_project_path = coalesce(v_clean_local_path, local_project_path),
           lease_expires_at = NULL,
           error_message = NULL,
           completed_at = v_now,
           updated_at = v_now
     WHERE id = p_job_id
    RETURNING * INTO v_job;

    IF v_job.job_type = 'short_repurpose' AND v_job.video_short_id IS NOT NULL THEN
        UPDATE geek_video.video_shorts
           SET status = 'rendered',
               output_media_id = coalesce(p_output_media_id, output_media_id),
               thumbnail_media_id = coalesce(p_thumbnail_media_id, thumbnail_media_id),
               local_project_path = coalesce(v_clean_local_path, local_project_path),
               updated_at = v_now
         WHERE id = v_job.video_short_id;
    ELSIF v_job.job_type IN ('long_form', 're_export') THEN
        SELECT vp.long_form_media_id
          INTO v_prev_long_form_media_id
          FROM geek_video.video_projects vp
         WHERE vp.id = v_job.video_project_id
           FOR UPDATE;

        UPDATE geek_video.video_projects
           SET status = 'rendered',
               long_form_media_id = coalesce(p_output_media_id, long_form_media_id),
               thumbnail_media_id = coalesce(p_thumbnail_media_id, thumbnail_media_id),
               duration_ms = p_duration_ms,
               local_project_path = coalesce(v_clean_local_path, local_project_path),
               updated_at = v_now
         WHERE id = v_job.video_project_id;

        IF p_output_media_id IS NOT NULL AND v_prev_long_form_media_id IS DISTINCT FROM p_output_media_id THEN
            IF pg_catalog.to_regclass('geek_publishing.posts') IS NOT NULL THEN
                UPDATE geek_video.video_shorts s
                   SET status = 'source_changed',
                       updated_at = v_now
                 WHERE s.video_project_id = v_job.video_project_id
                   AND (v_prev_long_form_media_id IS NOT NULL OR s.status = 'rendered')
                   AND s.status IN ('planned', 'rendered', 'failed')
                   AND NOT EXISTS (
                       SELECT 1
                         FROM geek_publishing.posts p
                        WHERE p.workspace_id = s.workspace_id
                          AND s.output_media_id IS NOT NULL
                          AND p.media_id = s.output_media_id
                          AND p.status IN ('scheduled', 'publishing', 'published')
                   );
            ELSE
                UPDATE geek_video.video_shorts s
                   SET status = 'source_changed',
                       updated_at = v_now
                 WHERE s.video_project_id = v_job.video_project_id
                   AND (v_prev_long_form_media_id IS NOT NULL OR s.status = 'rendered')
                   AND s.status IN ('planned', 'rendered', 'failed');
            END IF;
        END IF;
    END IF;

    RETURN NEXT v_job;
END;
$$;

CREATE OR REPLACE FUNCTION geek_video.fail_render_job(
    p_job_id        uuid,
    p_worker_id     text,
    p_error_message text
)
RETURNS SETOF geek_video.render_jobs
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_worker  text := btrim(coalesce(p_worker_id, ''));
    v_now     timestamptz := pg_catalog.clock_timestamp();
    v_job     geek_video.render_jobs%ROWTYPE;
    v_message text := coalesce(nullif(left(btrim(coalesce(p_error_message, '')), 2000), ''), 'Render job failed.');
BEGIN
    IF v_worker = '' THEN
        RAISE EXCEPTION 'worker_id is required';
    END IF;

    SELECT *
      INTO v_job
      FROM geek_video.render_jobs
     WHERE id = p_job_id
       FOR UPDATE;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    IF v_job.worker_id IS DISTINCT FROM v_worker
       OR v_job.status IN ('ready', 'cancelled', 'failed', 'queued') THEN
        RETURN;
    END IF;

    UPDATE geek_video.render_jobs
       SET status = 'failed',
           error_message = v_message,
           lease_expires_at = NULL,
           completed_at = v_now,
           updated_at = v_now
     WHERE id = p_job_id
    RETURNING * INTO v_job;

    IF v_job.video_short_id IS NOT NULL THEN
        UPDATE geek_video.video_shorts
           SET status = 'failed',
               updated_at = v_now
         WHERE id = v_job.video_short_id
           AND status IN ('queued', 'rendering');
    ELSIF v_job.job_type = 're_export' THEN
        UPDATE geek_video.video_projects
           SET status = CASE WHEN long_form_media_id IS NOT NULL THEN 'rendered' ELSE 'failed' END,
               updated_at = v_now
         WHERE id = v_job.video_project_id
           AND status IN ('queued', 'rendering');
    ELSIF v_job.job_type = 'long_form' THEN
        UPDATE geek_video.video_projects
           SET status = 'failed',
               updated_at = v_now
         WHERE id = v_job.video_project_id
           AND status IN ('queued', 'rendering');
    END IF;

    RETURN NEXT v_job;
END;
$$;

REVOKE ALL ON FUNCTION geek_video.resolve_tenant_brand_by_host(text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.resolve_tenant_brand_by_host(text) TO geek_video_app;

REVOKE ALL ON FUNCTION geek_video.get_render_job_for_worker(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.get_render_job_for_worker(uuid) TO geek_video_app;

REVOKE ALL ON FUNCTION geek_video.claim_next_render_job(text, integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.claim_next_render_job(text, integer) TO geek_video_app;

REVOKE ALL ON FUNCTION geek_video.claim_render_job(uuid, text, integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.claim_render_job(uuid, text, integer) TO geek_video_app;

REVOKE ALL ON FUNCTION geek_video.extend_render_job_lease(uuid, text, integer, text, integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.extend_render_job_lease(uuid, text, integer, text, integer) TO geek_video_app;

REVOKE ALL ON FUNCTION geek_video.complete_render_job(uuid, text, uuid, uuid, integer, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.complete_render_job(uuid, text, uuid, uuid, integer, text) TO geek_video_app;

REVOKE ALL ON FUNCTION geek_video.fail_render_job(uuid, text, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.fail_render_job(uuid, text, text) TO geek_video_app;

-- Atomic workspace-scoped job cancellation (SECURITY INVOKER preserves FORCE RLS under geek_video_app).
CREATE OR REPLACE FUNCTION geek_video.cancel_render_job(p_job_id uuid)
RETURNS SETOF geek_video.render_jobs
LANGUAGE plpgsql
SECURITY INVOKER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_now timestamptz := pg_catalog.clock_timestamp();
    v_job geek_video.render_jobs%ROWTYPE;
BEGIN
    SELECT *
      INTO v_job
      FROM geek_video.render_jobs
     WHERE id = p_job_id
       FOR UPDATE;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    IF v_job.status IN ('ready', 'failed', 'cancelled') THEN
        RETURN;
    END IF;

    UPDATE geek_video.render_jobs
       SET status = 'cancelled',
           lease_expires_at = NULL,
           completed_at = v_now,
           updated_at = v_now
     WHERE id = p_job_id
       AND status NOT IN ('ready', 'failed', 'cancelled')
    RETURNING * INTO v_job;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    IF v_job.video_short_id IS NOT NULL THEN
        UPDATE geek_video.video_shorts
           SET status = CASE WHEN output_media_id IS NOT NULL THEN 'rendered' ELSE 'planned' END,
               updated_at = v_now
         WHERE id = v_job.video_short_id
           AND status IN ('queued', 'rendering');
    ELSIF v_job.job_type IN ('long_form', 're_export') THEN
        UPDATE geek_video.video_projects vp
           SET status = CASE
                            WHEN vp.long_form_media_id IS NOT NULL THEN 'rendered'
                            WHEN EXISTS (
                                SELECT 1
                                  FROM geek_video.video_storyboards sb
                                 WHERE sb.video_project_id = vp.id
                            ) THEN 'storyboard_ready'
                            ELSE 'draft'
                        END,
               updated_at = v_now
         WHERE vp.id = v_job.video_project_id
           AND vp.status IN ('queued', 'rendering');
    END IF;

    RETURN NEXT v_job;
END;
$$;

REVOKE ALL ON FUNCTION geek_video.cancel_render_job(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.cancel_render_job(uuid) TO geek_video_app;
