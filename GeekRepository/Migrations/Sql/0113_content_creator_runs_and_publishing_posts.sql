-- 0113: the GeekAPI restructure (Geek-Social-v2/plans/geekapi-methods-and-scheduler.md, Step 5). Every row is kept.
--
-- Content Creator owns the multi-agent runs, their steps, their drafts and the CTA library (content_creator). Publishing owns posts,
-- connected accounts and connect choices (geek_publishing). The workspace both belong to is geek_workspaces.workspaces, one per
-- GeekOAuth user as the tenant was. tenant_id becomes workspace_id everywhere, and a run's step names its run_id.
--
-- held_posts splits at the seam between a run and Publishing: every row becomes a draft (content_creator.agent_run_drafts) keeping its
-- id, and every row past draft also becomes a post (geek_publishing.posts) holding a copy of it, with draft_id naming that draft. A
-- post is scheduled, publishing, published or failed; unscheduling deletes it and the draft stays. A draft may have several posts, one
-- under way per account at a time.
--
-- geek_repurposing.held_posts itself is kept, with its foreign keys dropped so it holds nothing else in place, until Jeff agrees to
-- drop it; geek_repurposing then holds only it and its trigger's function.
--
-- Constraint and index names are renamed by one rule (pg_temp.renamed_0113) applied to the names each table actually has, so no old
-- name is typed here to be got wrong; the script runs once, in the runner's transaction, and a name it cannot rename fails it whole.

CREATE SCHEMA IF NOT EXISTS content_creator;
CREATE SCHEMA IF NOT EXISTS geek_publishing;
CREATE SCHEMA IF NOT EXISTS geek_workspaces;

-- ----- The renaming rule -----

CREATE FUNCTION pg_temp.renamed_0113(old_name text)
RETURNS text
LANGUAGE sql
IMMUTABLE
AS $$
    SELECT regexp_replace(
           regexp_replace(
           regexp_replace(
           regexp_replace(
           regexp_replace(
           regexp_replace(
           regexp_replace(
           regexp_replace(old_name,
               '^chk_repurpose_source_valid$', 'ck_agent_runs_source'),
               'repurpose_workflows', 'agent_runs'),
               'workflow_step_logs', 'agent_run_steps'),
               '(^|_)(repurposing_)?tenants(_|$)', '\1workspaces\3'),
               'workflow_id', 'run_id'),
               '_workflow_tenant$|_workflow$', '_run'),
               'tenant_id', 'workspace_id'),
               '_tenant(_|$)', '_workspace\1');
$$;

CREATE FUNCTION pg_temp.rename_constraints_and_indexes_0113(target regclass)
RETURNS void
LANGUAGE plpgsql
AS $$
DECLARE
    item record;
    target_schema text := (SELECT n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.oid = target);
BEGIN
    -- Renaming a primary key or unique constraint renames its index with it.
    FOR item IN SELECT conname FROM pg_constraint WHERE conrelid = target LOOP
        IF pg_temp.renamed_0113(item.conname) <> item.conname THEN
            EXECUTE format('ALTER TABLE %s RENAME CONSTRAINT %I TO %I', target, item.conname, pg_temp.renamed_0113(item.conname));
        END IF;
    END LOOP;

    -- The indexes no constraint of this table owns.
    FOR item IN
        SELECT i.relname AS index_name
          FROM pg_index x
          JOIN pg_class i ON i.oid = x.indexrelid
         WHERE x.indrelid = target
           AND NOT EXISTS (
               SELECT 1 FROM pg_constraint c
                WHERE c.conindid = x.indexrelid AND c.conrelid = target AND c.contype IN ('p', 'u', 'x'))
    LOOP
        IF pg_temp.renamed_0113(item.index_name) <> item.index_name THEN
            EXECUTE format('ALTER INDEX %I.%I RENAME TO %I', target_schema, item.index_name, pg_temp.renamed_0113(item.index_name));
        END IF;
    END LOOP;
END
$$;

-- ----- held_posts: an archive that holds nothing in place -----

DO $$
DECLARE
    item record;
BEGIN
    FOR item IN SELECT conname FROM pg_constraint WHERE conrelid = 'geek_repurposing.held_posts'::regclass AND contype = 'f' LOOP
        EXECUTE format('ALTER TABLE geek_repurposing.held_posts DROP CONSTRAINT %I', item.conname);
    END LOOP;
END
$$;

COMMENT ON TABLE geek_repurposing.held_posts IS
    'Archived by 0113: its rows were copied to content_creator.agent_run_drafts and geek_publishing.posts. Nothing reads or writes it; it is dropped once Jeff agrees.';

-- ----- Trigger functions, one per schema -----

CREATE OR REPLACE FUNCTION content_creator.set_row_updated_at()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    NEW.updated_at = now();
    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION geek_publishing.set_row_updated_at()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    NEW.updated_at = now();
    RETURN NEW;
END;
$$;

-- ----- Workspaces -----

ALTER TABLE geek_repurposing.tenants SET SCHEMA geek_workspaces;
ALTER TABLE geek_workspaces.tenants RENAME TO workspaces;
SELECT pg_temp.rename_constraints_and_indexes_0113('geek_workspaces.workspaces');

-- ----- Content Creator: runs -----

ALTER TABLE geek_repurposing.repurpose_workflows SET SCHEMA content_creator;
ALTER TABLE content_creator.repurpose_workflows RENAME TO agent_runs;
ALTER TABLE content_creator.agent_runs RENAME COLUMN tenant_id TO workspace_id;
ALTER TABLE content_creator.agent_runs ADD COLUMN method varchar(32) NOT NULL DEFAULT 'repurpose';
ALTER TABLE content_creator.agent_runs ALTER COLUMN method DROP DEFAULT;
ALTER TABLE content_creator.agent_runs ADD CONSTRAINT ck_agent_runs_method CHECK (method IN ('repurpose'));
DROP TRIGGER trg_repurpose_workflows_updated_at ON content_creator.agent_runs;
CREATE TRIGGER trg_agent_runs_updated_at
    BEFORE UPDATE ON content_creator.agent_runs
    FOR EACH ROW EXECUTE FUNCTION content_creator.set_row_updated_at();
SELECT pg_temp.rename_constraints_and_indexes_0113('content_creator.agent_runs');

-- ----- Content Creator: steps -----

ALTER TABLE geek_repurposing.workflow_step_logs SET SCHEMA content_creator;
ALTER TABLE content_creator.workflow_step_logs RENAME TO agent_run_steps;
ALTER TABLE content_creator.agent_run_steps RENAME COLUMN workflow_id TO run_id;
ALTER TABLE content_creator.agent_run_steps RENAME COLUMN tenant_id TO workspace_id;
SELECT pg_temp.rename_constraints_and_indexes_0113('content_creator.agent_run_steps');

DO $$
BEGIN
    EXECUTE format('ALTER SEQUENCE %s RENAME TO agent_run_steps_seq_seq', pg_get_serial_sequence('content_creator.agent_run_steps', 'seq'));
END
$$;

-- ----- Content Creator: the CTA library -----

ALTER TABLE geek_repurposing.ctas SET SCHEMA content_creator;
ALTER TABLE content_creator.ctas RENAME COLUMN tenant_id TO workspace_id;
DROP TRIGGER trg_ctas_updated_at ON content_creator.ctas;
CREATE TRIGGER trg_ctas_updated_at
    BEFORE UPDATE ON content_creator.ctas
    FOR EACH ROW EXECUTE FUNCTION content_creator.set_row_updated_at();
SELECT pg_temp.rename_constraints_and_indexes_0113('content_creator.ctas');

-- ----- Content Creator: drafts -----

CREATE TABLE content_creator.agent_run_drafts (
    id              uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id    uuid         NOT NULL,
    run_id          uuid         NULL,
    method          varchar(32)  NOT NULL,
    platform        varchar(32)  NOT NULL,
    post_type       varchar(32)  NOT NULL,
    title           varchar(255) NULL,
    body_text       text         NOT NULL,
    media_id        uuid         NULL,
    carousel_slides jsonb        NULL,
    hashtags        jsonb        NULL,
    created_at      timestamptz  NOT NULL DEFAULT now(),
    updated_at      timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_agent_run_drafts_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT uq_agent_run_drafts_workspace_id UNIQUE (workspace_id, id),
    CONSTRAINT fk_agent_run_drafts_run
        FOREIGN KEY (workspace_id, run_id)
        REFERENCES content_creator.agent_runs (workspace_id, id) ON DELETE SET NULL (run_id),
    CONSTRAINT ck_agent_run_drafts_method CHECK (method IN ('repurpose')),
    CONSTRAINT ck_agent_run_drafts_platform CHECK (platform IN ('linkedin', 'youtube', 'facebook', 'instagram')),
    CONSTRAINT ck_agent_run_drafts_post_type CHECK (post_type IN (
        'article', 'authority_post', 'carousel_pdf', 'short_video', 'short_script')),
    CONSTRAINT ck_agent_run_drafts_platform_fits CHECK (
        (post_type IN ('article', 'authority_post', 'carousel_pdf') AND platform = 'linkedin') OR
        (post_type = 'short_script' AND platform = 'youtube') OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram'))),
    CONSTRAINT ck_agent_run_drafts_body CHECK (length(btrim(body_text)) > 0),
    CONSTRAINT ck_agent_run_drafts_carousel CHECK (
        (post_type = 'carousel_pdf') = (carousel_slides IS NOT NULL)
        AND (carousel_slides IS NULL OR jsonb_typeof(carousel_slides) = 'array')),
    CONSTRAINT ck_agent_run_drafts_hashtags CHECK (
        hashtags IS NULL OR (post_type = 'authority_post' AND jsonb_typeof(hashtags) = 'array')),
    CONSTRAINT ck_agent_run_drafts_short_video_media CHECK (post_type <> 'short_video' OR media_id IS NOT NULL)
);

CREATE INDEX ix_agent_run_drafts_workspace
    ON content_creator.agent_run_drafts (workspace_id, created_at DESC);
CREATE INDEX ix_agent_run_drafts_run
    ON content_creator.agent_run_drafts (workspace_id, run_id)
    WHERE run_id IS NOT NULL;
CREATE INDEX ix_agent_run_drafts_media
    ON content_creator.agent_run_drafts (workspace_id, media_id)
    WHERE media_id IS NOT NULL;

CREATE TRIGGER trg_agent_run_drafts_updated_at
    BEFORE UPDATE ON content_creator.agent_run_drafts
    FOR EACH ROW EXECUTE FUNCTION content_creator.set_row_updated_at();

INSERT INTO content_creator.agent_run_drafts (
    id, workspace_id, run_id, method, platform, post_type, title, body_text, media_id, carousel_slides, hashtags, created_at, updated_at)
SELECT id, tenant_id, workflow_id, 'repurpose', platform, post_type, title, body_text, media_id, carousel_slides, hashtags, created_at, updated_at
  FROM geek_repurposing.held_posts;

-- ----- Publishing: connected accounts and connect choices -----

ALTER TABLE geek_repurposing.social_accounts SET SCHEMA geek_publishing;
ALTER TABLE geek_publishing.social_accounts RENAME COLUMN tenant_id TO workspace_id;
DROP TRIGGER trg_social_accounts_updated_at ON geek_publishing.social_accounts;
CREATE TRIGGER trg_social_accounts_updated_at
    BEFORE UPDATE ON geek_publishing.social_accounts
    FOR EACH ROW EXECUTE FUNCTION geek_publishing.set_row_updated_at();
SELECT pg_temp.rename_constraints_and_indexes_0113('geek_publishing.social_accounts');

ALTER TABLE geek_repurposing.connect_choices SET SCHEMA geek_publishing;
ALTER TABLE geek_publishing.connect_choices RENAME COLUMN tenant_id TO workspace_id;
SELECT pg_temp.rename_constraints_and_indexes_0113('geek_publishing.connect_choices');

-- ----- Publishing: posts -----

CREATE TABLE geek_publishing.posts (
    id                      uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id            uuid         NOT NULL,
    draft_id                uuid         NULL,
    platform                varchar(32)  NOT NULL,
    post_type               varchar(32)  NOT NULL,
    title                   varchar(255) NULL,
    body_text               text         NOT NULL,
    media_id                uuid         NULL,
    carousel_slides         jsonb        NULL,
    hashtags                jsonb        NULL,
    account_id              uuid         NULL,
    status                  varchar(24)  NOT NULL,
    scheduled_for           timestamptz  NOT NULL,
    published_at            timestamptz  NULL,
    error_message           text         NULL,
    platform_media_id       varchar(255) NULL,
    prepared_at             timestamptz  NULL,
    claim_id                varchar(64)  NULL,
    claimed_until           timestamptz  NULL,
    platform_post_id        varchar(255) NULL,
    youtube_privacy         varchar(16)  NULL,
    youtube_made_for_kids   boolean      NULL,
    youtube_altered_content boolean      NULL,
    created_at              timestamptz  NOT NULL DEFAULT now(),
    updated_at              timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_posts_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT fk_posts_draft
        FOREIGN KEY (workspace_id, draft_id)
        REFERENCES content_creator.agent_run_drafts (workspace_id, id) ON DELETE SET NULL (draft_id),
    CONSTRAINT fk_posts_account
        FOREIGN KEY (workspace_id, account_id)
        REFERENCES geek_publishing.social_accounts (workspace_id, id) ON DELETE SET NULL (account_id),
    CONSTRAINT ck_posts_status CHECK (status IN ('scheduled', 'publishing', 'published', 'failed')),
    CONSTRAINT ck_posts_platform CHECK (platform IN ('linkedin', 'youtube', 'facebook', 'instagram')),
    CONSTRAINT ck_posts_post_type CHECK (post_type IN ('authority_post', 'carousel_pdf', 'short_video')),
    CONSTRAINT ck_posts_platform_fits CHECK (
        (post_type IN ('authority_post', 'carousel_pdf') AND platform = 'linkedin') OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram'))),
    CONSTRAINT ck_posts_body CHECK (length(btrim(body_text)) > 0),
    CONSTRAINT ck_posts_carousel CHECK (
        (post_type = 'carousel_pdf') = (carousel_slides IS NOT NULL)
        AND (carousel_slides IS NULL OR jsonb_typeof(carousel_slides) = 'array')),
    CONSTRAINT ck_posts_hashtags CHECK (
        hashtags IS NULL OR (post_type = 'authority_post' AND jsonb_typeof(hashtags) = 'array')),
    CONSTRAINT ck_posts_short_video_media CHECK (post_type <> 'short_video' OR media_id IS NOT NULL),
    CONSTRAINT ck_posts_under_way_account CHECK (status NOT IN ('scheduled', 'publishing') OR account_id IS NOT NULL),
    CONSTRAINT ck_posts_claim CHECK ((status = 'publishing') = (claim_id IS NOT NULL AND claimed_until IS NOT NULL)),
    CONSTRAINT ck_posts_published CHECK ((status = 'published') = (published_at IS NOT NULL)),
    CONSTRAINT ck_posts_failed CHECK (
        status <> 'failed' OR (error_message IS NOT NULL AND length(btrim(error_message)) > 0)),
    CONSTRAINT ck_posts_prepared CHECK ((platform_media_id IS NULL) = (prepared_at IS NULL)),
    CONSTRAINT ck_posts_platform_post CHECK (platform_post_id IS NULL OR status = 'published'),
    CONSTRAINT ck_posts_youtube_privacy CHECK (youtube_privacy IN ('public', 'unlisted', 'private')),
    CONSTRAINT ck_posts_youtube_settings CHECK (
        CASE
            WHEN post_type <> 'short_video' OR platform <> 'youtube' THEN
                youtube_privacy IS NULL AND youtube_made_for_kids IS NULL AND youtube_altered_content IS NULL
            WHEN status IN ('scheduled', 'publishing', 'published') THEN
                youtube_privacy IS NOT NULL AND youtube_made_for_kids IS NOT NULL AND youtube_altered_content IS NOT NULL
            ELSE
                (youtube_privacy IS NULL) = (youtube_made_for_kids IS NULL)
                AND (youtube_made_for_kids IS NULL) = (youtube_altered_content IS NULL)
        END)
);

CREATE INDEX ix_posts_workspace_status
    ON geek_publishing.posts (workspace_id, status, scheduled_for);
CREATE INDEX ix_posts_draft
    ON geek_publishing.posts (draft_id)
    WHERE draft_id IS NOT NULL;
CREATE UNIQUE INDEX ux_posts_draft_account_under_way
    ON geek_publishing.posts (draft_id, account_id)
    WHERE status IN ('scheduled', 'publishing');
CREATE INDEX ix_posts_scheduler
    ON geek_publishing.posts (status, scheduled_for)
    WHERE status IN ('scheduled', 'publishing');
CREATE INDEX ix_posts_account
    ON geek_publishing.posts (workspace_id, account_id)
    WHERE account_id IS NOT NULL;
CREATE INDEX ix_posts_media
    ON geek_publishing.posts (workspace_id, media_id)
    WHERE media_id IS NOT NULL;

CREATE TRIGGER trg_posts_updated_at
    BEFORE UPDATE ON geek_publishing.posts
    FOR EACH ROW EXECUTE FUNCTION geek_publishing.set_row_updated_at();

INSERT INTO geek_publishing.posts (
    workspace_id, draft_id, platform, post_type, title, body_text, media_id, carousel_slides, hashtags, account_id, status,
    scheduled_for, published_at, error_message, platform_media_id, prepared_at, claim_id, claimed_until, platform_post_id,
    youtube_privacy, youtube_made_for_kids, youtube_altered_content, created_at, updated_at)
SELECT tenant_id, id, platform, post_type, title, body_text, media_id, carousel_slides, hashtags, account_id, status,
       scheduled_for, published_at, error_message, platform_media_id, prepared_at, claim_id, claimed_until, platform_post_id,
       youtube_privacy, youtube_made_for_kids, youtube_altered_content, created_at, updated_at
  FROM geek_repurposing.held_posts
 WHERE status <> 'draft';

DROP FUNCTION pg_temp.rename_constraints_and_indexes_0113(regclass);
DROP FUNCTION pg_temp.renamed_0113(text);
