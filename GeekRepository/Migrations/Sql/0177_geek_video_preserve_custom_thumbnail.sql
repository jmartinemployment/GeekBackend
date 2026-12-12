-- Forward idempotent migration for production Postgres (0152 and 0157 are already applied in schema_migrations).
-- Preserves any custom AI-generated video_projects.thumbnail_media_id across long_form and re_export completions
-- while still recording the worker's preview_frame on render_jobs.thumbnail_media_id and populating
-- video_projects.thumbnail_media_id whenever it is NULL.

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
    v_worker                  text := btrim(coalesce(p_worker_id, ''));
    v_now                     timestamptz := pg_catalog.clock_timestamp();
    v_job                     geek_video.render_jobs%ROWTYPE;
    v_prev_long_form_media_id uuid;
    v_clean_local_path        text := nullif(btrim(coalesce(p_local_project_path, '')), '');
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
               thumbnail_media_id = coalesce(thumbnail_media_id, p_thumbnail_media_id),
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

REVOKE ALL ON FUNCTION geek_video.complete_render_job(uuid, text, uuid, uuid, integer, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION geek_video.complete_render_job(uuid, text, uuid, uuid, integer, text) TO geek_video_app;
