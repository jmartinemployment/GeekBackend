-- 0127: the daily posts. Each day a workspace's daily plan writes one graphic for each of four places (Facebook Page, Instagram,
-- LinkedIn Page, Google Business Profile), Problem, Prize or News by the day, and each waits in the Planner on its day for the
-- person's approval. Nothing here schedules or publishes anything.
--
-- Additive only. No table, column or row is dropped. Every column added is nullable or has a default every existing row satisfies, and
-- each check this script replaces admits every row the one before it admitted:
--   ck_agent_run_drafts_method          'repurpose' as before, and 'daily_post';
--   ck_agent_run_drafts_platform        the six places as before, and 'google_business';
--   ck_agent_run_drafts_platform_fits   the pairs of 0116 as before, and a graphic on 'google_business'.
-- Existing drafts read as approved (review_state defaults to 'approved'), have no day and no kind, and stay 'repurpose' drafts.

-- ----- Drafts: approval, day and kind -----

ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS review_state varchar(16) NOT NULL DEFAULT 'approved';
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS reviewed_at timestamptz NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS planned_for date NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS post_kind varchar(16) NULL;

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_review_state;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_review_state CHECK (review_state IN ('waiting', 'rewriting', 'approved', 'stopped'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_post_kind;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_post_kind CHECK (post_kind IS NULL OR post_kind IN ('problem', 'prize', 'news'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_method;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_method CHECK (method IN ('repurpose', 'daily_post'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_platform;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_platform CHECK (platform IN ('linkedin', 'youtube', 'facebook', 'instagram', 'meta_ads', 'google_ads', 'google_business'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_platform_fits;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_platform_fits CHECK (
        (post_type IN ('article', 'carousel_pdf') AND platform = 'linkedin') OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook')) OR
        (post_type = 'short_script' AND platform = 'youtube') OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram')) OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram', 'meta_ads', 'google_ads', 'google_business')));

-- A daily draft is a graphic with its file on the media server, on one of the four places, on its day, of its kind, and belongs to no
-- run. No text-only daily draft on any place: a graphic already names its file (ck_agent_run_drafts_graphic_media), and this says so
-- for the daily drafts in one place. Every existing row is a 'repurpose' draft and passes.
ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_daily;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_daily CHECK (
        method <> 'daily_post' OR (
            run_id IS NULL
            AND post_type = 'graphic'
            AND media_id IS NOT NULL
            AND planned_for IS NOT NULL
            AND post_kind IS NOT NULL
            AND platform IN ('facebook', 'instagram', 'linkedin', 'google_business')));

-- A day and a kind belong to daily drafts alone. Every existing row has neither and passes.
ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_daily_fields;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_daily_fields CHECK (method = 'daily_post' OR (planned_for IS NULL AND post_kind IS NULL));

CREATE INDEX IF NOT EXISTS ix_agent_run_drafts_planned_for
    ON content_creator.agent_run_drafts (workspace_id, planned_for)
    WHERE planned_for IS NOT NULL;

-- One daily draft for each place on each day: writing a day again replaces its drafts rather than adding beside them.
CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_run_drafts_daily_place
    ON content_creator.agent_run_drafts (workspace_id, planned_for, platform)
    WHERE method = 'daily_post';

-- ----- The daily plan -----

-- What a workspace's daily posts are written about and when: one project, the partner of that project whose crawl the posts come from,
-- and the hour of the day, in its time zone, at which the next day's drafts are written. The robot mascot drawn on every graphic is a
-- file of the workspace on the media server (sent from the Media Library), named here; the logo is the workspace's chosen white logo.
-- The last day written and how it ended are kept on the row: a day ends ready or failed, with its reason, never running for ever (a day
-- still running when GeekAPI starts is failed by GeekAPI's start).
CREATE TABLE IF NOT EXISTS content_creator.daily_post_plans (
    id               uuid          PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id     uuid          NOT NULL,
    project_id       uuid          NOT NULL,
    partner_url      varchar(2048) NOT NULL,
    enabled          boolean       NOT NULL DEFAULT true,
    hour             smallint      NOT NULL DEFAULT 7,
    time_zone        varchar(64)   NOT NULL DEFAULT 'America/New_York',
    mascot_media_id  uuid          NULL,
    last_day         date          NULL,
    last_state       varchar(16)   NULL,
    last_error       text          NULL,
    last_started_at  timestamptz   NULL,
    last_finished_at timestamptz   NULL,
    created_at       timestamptz   NOT NULL DEFAULT now(),
    updated_at       timestamptz   NOT NULL DEFAULT now(),
    CONSTRAINT fk_daily_post_plans_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT uq_daily_post_plans_workspace_id UNIQUE (workspace_id, id),
    CONSTRAINT uq_daily_post_plans_partner UNIQUE (workspace_id, project_id, partner_url),
    CONSTRAINT ck_daily_post_plans_partner_url CHECK (partner_url ~ '^https?://[^[:space:][:cntrl:]]+$'),
    CONSTRAINT ck_daily_post_plans_hour CHECK (hour BETWEEN 0 AND 23),
    CONSTRAINT ck_daily_post_plans_time_zone CHECK (length(btrim(time_zone)) BETWEEN 1 AND 64),
    CONSTRAINT ck_daily_post_plans_last_state CHECK (last_state IS NULL OR last_state IN ('running', 'ready', 'failed')),
    CONSTRAINT ck_daily_post_plans_last_run CHECK ((last_state IS NULL) = (last_day IS NULL)),
    CONSTRAINT ck_daily_post_plans_failed CHECK (
        last_state IS DISTINCT FROM 'failed' OR (last_error IS NOT NULL AND length(btrim(last_error)) > 0))
);

-- One plan writes a workspace's day: one post for each place each day.
CREATE UNIQUE INDEX IF NOT EXISTS ux_daily_post_plans_one_enabled
    ON content_creator.daily_post_plans (workspace_id)
    WHERE enabled;
