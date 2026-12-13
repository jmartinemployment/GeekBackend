-- 0186: Geek-Video per-tenant render quotas, fair multi-tenant round-robin dispatch,
-- and idempotent billing outbox events for geek-accounting (Track P4.2 & P4.3).
--
-- Forward idempotent migration for production Postgres. Mirrors 0152_geek_video_schema.sql:
-- every new tenant table carries workspace_id and enforces FORCE ROW LEVEL SECURITY under
-- geek_video_app, while cross-workspace dispatch and billing outbox lifecycle run through
-- narrow SECURITY DEFINER functions with search_path pinned to pg_catalog, geek_video.

-- 1. Per-tenant render quotas (optional override row per workspace; defaults are 2 concurrent, 20 daily, 200 monthly)
CREATE TABLE IF NOT EXISTS geek_video.tenant_render_quotas (
    workspace_id         uuid        PRIMARY KEY REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    max_concurrent_jobs  integer     NOT NULL DEFAULT 2,
    daily_render_limit   integer     NOT NULL DEFAULT 20,
    monthly_render_limit integer     NOT NULL DEFAULT 200,
    updated_at           timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_tenant_render_quotas_max_concurrent CHECK (max_concurrent_jobs BETWEEN 1 AND 50),
    CONSTRAINT ck_tenant_render_quotas_daily_limit CHECK (daily_render_limit BETWEEN 1 AND 5000),
    CONSTRAINT ck_tenant_render_quotas_monthly_limit CHECK (monthly_render_limit BETWEEN 1 AND 100000)
);

-- 2. Billing outbox events (strictly once-per-render-job idempotency via UNIQUE render_job_id)
CREATE TABLE IF NOT EXISTS geek_video.billing_outbox_events (
    id              uuid        PRIMARY KEY,
    workspace_id    uuid        NOT NULL REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    render_job_id   uuid        NOT NULL,
    event_type      text        NOT NULL,
    subject         text        NOT NULL,
    payload_json    jsonb       NOT NULL,
    status          text        NOT NULL DEFAULT 'pending',
    attempts        integer     NOT NULL DEFAULT 0,
    next_attempt_at timestamptz NOT NULL DEFAULT now(),
    delivered_at    timestamptz NULL,
    last_error      text        NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    updated_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_billing_outbox_events_render_job UNIQUE (render_job_id),
    CONSTRAINT ck_billing_outbox_events_event_type CHECK (char_length(btrim(event_type)) BETWEEN 1 AND 160),
    CONSTRAINT ck_billing_outbox_events_subject CHECK (char_length(btrim(subject)) BETWEEN 1 AND 300),
    CONSTRAINT ck_billing_outbox_events_payload CHECK (jsonb_typeof(payload_json) = 'object'),
    CONSTRAINT ck_billing_outbox_events_status CHECK (status IN ('pending', 'delivered', 'dead_letter')),
    CONSTRAINT ck_billing_outbox_events_attempts CHECK (attempts >= 0)
);

CREATE INDEX IF NOT EXISTS ix_billing_outbox_pending
    ON geek_video.billing_outbox_events (next_attempt_at ASC, created_at ASC)
    WHERE status = 'pending';

CREATE INDEX IF NOT EXISTS ix_billing_outbox_workspace_created
    ON geek_video.billing_outbox_events (workspace_id, created_at DESC, id);

-- Supporting indexes for workspace quota counting and fair multi-tenant worker dispatch
CREATE INDEX IF NOT EXISTS ix_render_jobs_workspace_created
    ON geek_video.render_jobs (workspace_id, created_at DESC, id);

CREATE INDEX IF NOT EXISTS ix_render_jobs_workspace_active
    ON geek_video.render_jobs (workspace_id, lease_expires_at)
    WHERE status IN ('claimed', 'generating_speech', 'assembling', 'exporting', 'uploading');

-- Strict FORCE ROW LEVEL SECURITY across both new tenant tables
DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY[
        'tenant_render_quotas',
        'billing_outbox_events'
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

-- 3. Fair multi-tenant round-robin render job claim (exact same signature and return type as 0152)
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

    WITH active_counts AS (
        SELECT workspace_id,
               count(*)::integer AS active_count
          FROM geek_video.render_jobs
         WHERE status IN ('claimed', 'generating_speech', 'assembling', 'exporting', 'uploading')
           AND lease_expires_at > v_now
         GROUP BY workspace_id
    ),
    last_served AS (
        SELECT workspace_id,
               max(updated_at) AS last_claimed_at
          FROM geek_video.render_jobs
         WHERE worker_id IS NOT NULL
         GROUP BY workspace_id
    )
    SELECT rj.id
      INTO v_job_id
      FROM geek_video.render_jobs rj
      LEFT JOIN geek_video.tenant_render_quotas q
        ON q.workspace_id = rj.workspace_id
      LEFT JOIN active_counts ac
        ON ac.workspace_id = rj.workspace_id
      LEFT JOIN last_served ls
        ON ls.workspace_id = rj.workspace_id
     WHERE (
               rj.status = 'queued'
            OR (
                   rj.status IN ('claimed', 'generating_speech', 'assembling', 'exporting', 'uploading')
               AND (rj.lease_expires_at IS NULL OR rj.lease_expires_at <= v_now)
               )
           )
       AND coalesce(ac.active_count, 0) < coalesce(q.max_concurrent_jobs, 2)
     ORDER BY coalesce(ac.active_count, 0) ASC,
              coalesce(ls.last_claimed_at, 'epoch'::timestamptz) ASC,
              rj.created_at ASC,
              rj.id ASC
       FOR UPDATE OF rj SKIP LOCKED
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

REVOKE ALL ON FUNCTION geek_video.claim_next_render_job(text, integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.claim_next_render_job(text, integer) TO geek_video_app;

-- 4. Narrow SECURITY DEFINER functions for billing outbox enqueue, claim, delivery, and retry/dead-letter
CREATE OR REPLACE FUNCTION geek_video.enqueue_billing_outbox_event(
    p_id            uuid,
    p_workspace_id  uuid,
    p_render_job_id uuid,
    p_event_type    text,
    p_subject       text,
    p_payload_json  jsonb
)
RETURNS SETOF geek_video.billing_outbox_events
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_id         uuid := coalesce(nullif(p_id, '00000000-0000-0000-0000-000000000000'::uuid), gen_random_uuid());
    v_event_type text := btrim(coalesce(p_event_type, ''));
    v_subject    text := btrim(coalesce(p_subject, ''));
    v_now        timestamptz := pg_catalog.clock_timestamp();
BEGIN
    IF p_workspace_id IS NULL OR p_workspace_id = '00000000-0000-0000-0000-000000000000'::uuid THEN
        RAISE EXCEPTION 'workspace_id is required'
            USING ERRCODE = '22023';
    END IF;

    IF p_render_job_id IS NULL OR p_render_job_id = '00000000-0000-0000-0000-000000000000'::uuid THEN
        RAISE EXCEPTION 'render_job_id is required'
            USING ERRCODE = '22023';
    END IF;

    IF v_event_type = '' THEN
        RAISE EXCEPTION 'event_type is required'
            USING ERRCODE = '22023';
    END IF;

    IF v_subject = '' THEN
        RAISE EXCEPTION 'subject is required'
            USING ERRCODE = '22023';
    END IF;

    IF p_payload_json IS NULL OR jsonb_typeof(p_payload_json) <> 'object' THEN
        RAISE EXCEPTION 'payload_json must be a JSON object'
            USING ERRCODE = '22023';
    END IF;

    INSERT INTO geek_video.billing_outbox_events (
        id,
        workspace_id,
        render_job_id,
        event_type,
        subject,
        payload_json,
        status,
        attempts,
        next_attempt_at,
        created_at,
        updated_at
    )
    VALUES (
        v_id,
        p_workspace_id,
        p_render_job_id,
        v_event_type,
        v_subject,
        p_payload_json,
        'pending',
        0,
        v_now,
        v_now,
        v_now
    )
    ON CONFLICT (render_job_id) DO NOTHING;

    RETURN QUERY
    SELECT *
      FROM geek_video.billing_outbox_events
     WHERE render_job_id = p_render_job_id;
END;
$$;

CREATE OR REPLACE FUNCTION geek_video.claim_pending_billing_outbox_events(
    p_limit         integer,
    p_lease_seconds integer
)
RETURNS SETOF geek_video.billing_outbox_events
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_limit         integer := LEAST(GREATEST(coalesce(p_limit, 20), 1), 50);
    v_lease_seconds integer := LEAST(GREATEST(coalesce(p_lease_seconds, 60), 15), 3600);
    v_now           timestamptz := pg_catalog.clock_timestamp();
BEGIN
    RETURN QUERY
    WITH due AS (
        SELECT bo.id
          FROM geek_video.billing_outbox_events bo
         WHERE bo.status = 'pending'
           AND bo.next_attempt_at <= v_now
         ORDER BY bo.next_attempt_at ASC, bo.created_at ASC, bo.id ASC
           FOR UPDATE SKIP LOCKED
         LIMIT v_limit
    )
    UPDATE geek_video.billing_outbox_events bo
       SET next_attempt_at = v_now + pg_catalog.make_interval(secs => v_lease_seconds),
           updated_at = v_now
      FROM due
     WHERE bo.id = due.id
    RETURNING bo.*;
END;
$$;

CREATE OR REPLACE FUNCTION geek_video.mark_billing_outbox_delivered(p_event_id uuid)
RETURNS SETOF geek_video.billing_outbox_events
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_now timestamptz := pg_catalog.clock_timestamp();
BEGIN
    IF p_event_id IS NULL OR p_event_id = '00000000-0000-0000-0000-000000000000'::uuid THEN
        RAISE EXCEPTION 'event_id is required'
            USING ERRCODE = '22023';
    END IF;

    RETURN QUERY
    UPDATE geek_video.billing_outbox_events
       SET status = 'delivered',
           delivered_at = coalesce(delivered_at, v_now),
           last_error = NULL,
           updated_at = v_now
     WHERE id = p_event_id
    RETURNING *;
END;
$$;

CREATE OR REPLACE FUNCTION geek_video.mark_billing_outbox_failed(
    p_event_id        uuid,
    p_error           text,
    p_next_attempt_at timestamptz,
    p_dead_letter     boolean
)
RETURNS SETOF geek_video.billing_outbox_events
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, geek_video
AS $$
DECLARE
    v_now         timestamptz := pg_catalog.clock_timestamp();
    v_error       text := coalesce(nullif(left(btrim(coalesce(p_error, '')), 2000), ''), 'Webhook delivery failed.');
    v_dead_letter boolean := coalesce(p_dead_letter, false);
    v_next        timestamptz := coalesce(p_next_attempt_at, v_now + pg_catalog.make_interval(secs => 30));
BEGIN
    IF p_event_id IS NULL OR p_event_id = '00000000-0000-0000-0000-000000000000'::uuid THEN
        RAISE EXCEPTION 'event_id is required'
            USING ERRCODE = '22023';
    END IF;

    RETURN QUERY
    UPDATE geek_video.billing_outbox_events
       SET attempts = attempts + 1,
           last_error = v_error,
           status = CASE WHEN v_dead_letter THEN 'dead_letter' ELSE 'pending' END,
           next_attempt_at = CASE WHEN v_dead_letter THEN next_attempt_at ELSE v_next END,
           updated_at = v_now
     WHERE id = p_event_id
       AND status <> 'delivered'
    RETURNING *;
END;
$$;

REVOKE ALL ON FUNCTION geek_video.enqueue_billing_outbox_event(uuid, uuid, uuid, text, text, jsonb) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.enqueue_billing_outbox_event(uuid, uuid, uuid, text, text, jsonb) TO geek_video_app;

REVOKE ALL ON FUNCTION geek_video.claim_pending_billing_outbox_events(integer, integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.claim_pending_billing_outbox_events(integer, integer) TO geek_video_app;

REVOKE ALL ON FUNCTION geek_video.mark_billing_outbox_delivered(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.mark_billing_outbox_delivered(uuid) TO geek_video_app;

REVOKE ALL ON FUNCTION geek_video.mark_billing_outbox_failed(uuid, text, timestamptz, boolean) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.mark_billing_outbox_failed(uuid, text, timestamptz, boolean) TO geek_video_app;
